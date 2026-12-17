using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.AspNetCore.SignalR.Client;
using BILLIT.WhatsAppConnector.Services.WhatsApp;

namespace BILLIT.WhatsAppConnector.Services
{
    public class CloudHubRelay : BackgroundService
    {
        private readonly IPrinterService _printerService;
        private readonly IWhatsAppService _whatsAppService;
        private readonly ConnectorConfig _config;
        private readonly ILogger<CloudHubRelay> _logger;
        private HubConnection? _connection;
        private static readonly System.Threading.Channels.Channel<bool> _reconnectSignal =
            System.Threading.Channels.Channel.CreateUnbounded<bool>();

        public static string CurrentState { get; private set; } = "NotConfigured";
        public static string? LastError { get; private set; }

        public static void TriggerReconnect()
        {
            _reconnectSignal.Writer.TryWrite(true);
        }

        public CloudHubRelay(
            IPrinterService printerService,
            IWhatsAppService whatsAppService,
            ConnectorConfig config,
            ILogger<CloudHubRelay> logger)
        {
            _printerService = printerService;
            _whatsAppService = whatsAppService;
            _config = config;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Subscribe to WhatsApp events so any state changes are reported to the cloud hub
            _whatsAppService.StatusChanged += OnWhatsAppStatusChangedAsync;

            // Start WhatsApp service ONLY if configured to run and not Disabled
            if (_config.Mode != WhatsAppMode.Disabled)
            {
                try
                {
                    _logger.LogInformation("Starting WhatsApp provider ({Mode})...", _config.Mode);
                    await _whatsAppService.StartAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "WhatsApp provider startup encountered an issue. Printing remains 100% operational.");
                }
            }
            else
            {
                _logger.LogInformation("WhatsApp service is set to Disabled. Printing is active and offline-ready.");
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                if (!_config.IsCloudHubConfigured())
                {
                    CurrentState = "NotConfigured";
                    _logger.LogInformation("Cloud Hub is not configured. Running in Local Standalone Mode (Port {Port}).", _config.Port);
                    
                    var delayTask = Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                    var signalTask = _reconnectSignal.Reader.WaitToReadAsync(stoppingToken).AsTask();
                    var completed = await Task.WhenAny(delayTask, signalTask);
                    if (completed == signalTask && _reconnectSignal.Reader.TryRead(out _))
                    {
                        _logger.LogInformation("Cloud Hub configuration detected. Initiating connection immediately...");
                    }
                    continue;
                }

                try
                {
                    CurrentState = "Connecting";
                    await InitializeAndRunHubAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    CurrentState = "Disconnected";
                    LastError = ex.Message;
                    _logger.LogWarning(ex, "Cloud Hub relay disconnected. Retrying in 15 seconds...");
                    
                    var delayTask = Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
                    var signalTask = _reconnectSignal.Reader.WaitToReadAsync(stoppingToken).AsTask();
                    var completed = await Task.WhenAny(delayTask, signalTask);
                    if (completed == signalTask && _reconnectSignal.Reader.TryRead(out _))
                    {
                        _logger.LogInformation("Immediate reconnect signal received.");
                    }
                }
            }
        }

        private async Task InitializeAndRunHubAsync(CancellationToken ct)
        {
            if (_connection != null)
            {
                try { await _connection.DisposeAsync(); } catch { }
                _connection = null;
            }

            _connection = new HubConnectionBuilder()
                .WithUrl(_config.HubUrl, options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(_config.ConnectorToken);
                    options.HttpMessageHandlerFactory = handler =>
                    {
                        if (handler is HttpClientHandler clientHandler && ShouldBypassCertificateValidation())
                        {
                            _logger.LogWarning(
                                "⚠ TLS certificate validation is DISABLED for this connection because " +
                                "AllowInvalidHubCertificate=true and HubUrl targets a loopback address ({Url}). " +
                                "This is only intended for local development against an untrusted ASP.NET Core " +
                                "dev certificate. It has no effect on non-loopback HubUrls and must never be " +
                                "enabled for a production/hosted connector.",
                                _config.HubUrl);
                            clientHandler.ServerCertificateCustomValidationCallback =
                                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                        }
                        return handler;
                    };
                })
                .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1) })
                .Build();

            RegisterHubHandlers(_connection);

            await ConnectWithRetryAsync(ct);

            // 1. Report Printers (Guaranteed - Printing is priority 1)
            try
            {
                await ReportPrintersAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Initial printer reporting failed; will retry when requested.");
            }

            // 2. Report WhatsApp status only if WhatsApp is enabled on this agent
            if (_config.Mode != WhatsAppMode.Disabled)
            {
                try
                {
                    await PushCurrentWhatsAppStatusAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Initial WhatsApp status push skipped or failed.");
                }
            }

            // 3. Keep-alive Heartbeat loop while connected
            while (!ct.IsCancellationRequested && _connection.State == HubConnectionState.Connected)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(2), ct);
                    if (_connection.State == HubConnectionState.Connected)
                    {
                        await _connection.InvokeAsync("Heartbeat", ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Heartbeat ping failed");
                }
            }

            // If disconnected, pause with backoff before reconnecting to prevent tight loops
            if (_connection.State != HubConnectionState.Connected && !ct.IsCancellationRequested)
            {
                _logger.LogInformation("Cloud Hub disconnected. Backing off 30s before reconnecting...");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }

        private void RegisterHubHandlers(HubConnection conn)
        {
            // --- PRINTING COMMANDS (Priority 1) ---

            conn.On<PrintDocumentPayload>("PrintDocument", async payload =>
            {
                bool success = false;
                string? error = null;
                try
                {
                    _logger.LogInformation("Received remote PrintDocument request: Job {Id}, File '{File}', Printer '{Printer}', Paper '{Paper}'",
                        payload.PrintJobLogId, payload.FileName, payload.PrinterName ?? "Default", payload.PaperSize ?? "80mm");

                    var bytes = Convert.FromBase64String(payload.FileBase64);
                    (success, error) = await _printerService.PrintPdfAsync(
                        bytes,
                        payload.PrinterName,
                        payload.Copies <= 0 ? 1 : payload.Copies,
                        payload.PaperSize ?? "80mm",
                        payload.ScaleMode);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Remote print execution failed for Job {Id}", payload.PrintJobLogId);
                    error = ex.Message;
                }

                if (conn.State == HubConnectionState.Connected)
                {
                    try { await conn.InvokeAsync("ReportPrintResult", payload.PrintJobLogId, success, error); } catch { }
                }
            });

            conn.On<PrintRawPayload>("PrintRaw", async payload =>
            {
                bool success = false;
                string? error = null;
                try
                {
                    _logger.LogInformation("Received remote PrintRaw request for Printer '{Printer}'", payload.PrinterName ?? "Default");
                    var bytes = Convert.FromBase64String(payload.DataBase64);
                    (success, error) = await _printerService.PrintRawAsync(bytes, payload.PrinterName);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Remote raw print execution failed");
                    error = ex.Message;
                }

                if (payload.PrintJobLogId.HasValue && conn.State == HubConnectionState.Connected)
                {
                    try { await conn.InvokeAsync("ReportPrintResult", payload.PrintJobLogId.Value, success, error); } catch { }
                }
            });

            conn.On<PrinterActionPayload>("OpenCashDrawer", async payload =>
            {
                try
                {
                    _logger.LogInformation("Received remote OpenCashDrawer pulse request for Printer '{Printer}'", payload.PrinterName ?? "Default");
                    await _printerService.OpenCashDrawerAsync(payload.PrinterName);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "OpenCashDrawer failed");
                }
            });

            conn.On<PrinterActionPayload>("CutPaper", async payload =>
            {
                try
                {
                    _logger.LogInformation("Received remote CutPaper command for Printer '{Printer}'", payload.PrinterName ?? "Default");
                    await _printerService.CutPaperAsync(payload.PrinterName);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "CutPaper failed");
                }
            });

            conn.On("ListPrinters", async () =>
            {
                _logger.LogInformation("Received ListPrinters request from Cloud Hub.");
                await ReportPrintersAsync();
            });

            // --- WHATSAPP COMMANDS (User Option) ---

            conn.On("StartSession", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded StartSession. Activating WhatsApp service...");
                    await _whatsAppService.StartAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error starting WhatsApp session"); }
            });

            conn.On("EnableWhatsApp", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded EnableWhatsApp. Bringing WhatsApp alive...");
                    await _whatsAppService.StartAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error enabling WhatsApp"); }
            });

            conn.On("Disconnect", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded Disconnect. Returning WhatsApp to dead state...");
                    await _whatsAppService.DisconnectAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error disconnecting WhatsApp session"); }
            });

            conn.On("StopSession", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded StopSession. Returning WhatsApp to dead state...");
                    await _whatsAppService.DisconnectAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error stopping WhatsApp session"); }
            });

            conn.On("DisableWhatsApp", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded DisableWhatsApp. Returning WhatsApp to dead state...");
                    await _whatsAppService.DisconnectAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error disabling WhatsApp"); }
            });

            conn.On<SendTextPayload>("SendText", async payload =>
            {
                if (_config.Mode == WhatsAppMode.Disabled)
                {
                    _logger.LogWarning("Received SendText from cloud, but WhatsApp is Disabled on this connector station.");
                    if (conn.State == HubConnectionState.Connected)
                    {
                        try { await conn.InvokeAsync("ReportSendResult", payload.MessageLogId, false, (string?)null, "WhatsApp messaging is disabled on this local POS station."); } catch { }
                    }
                    return;
                }

                var (success, msgId, err) = await _whatsAppService.SendTextAsync(payload.MessageLogId, payload.To, payload.Message);
                if (conn.State == HubConnectionState.Connected)
                {
                    try { await conn.InvokeAsync("ReportSendResult", payload.MessageLogId, success, msgId, err); } catch { }
                }
            });

            conn.On<SendDocumentPayload>("SendDocument", async payload =>
            {
                if (_config.Mode == WhatsAppMode.Disabled)
                {
                    _logger.LogWarning("Received SendDocument from cloud, but WhatsApp is Disabled on this connector station.");
                    if (conn.State == HubConnectionState.Connected)
                    {
                        try { await conn.InvokeAsync("ReportSendResult", payload.MessageLogId, false, (string?)null, "WhatsApp messaging is disabled on this local POS station."); } catch { }
                    }
                    return;
                }

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(payload.FileBase64);
                }
                catch (Exception ex)
                {
                    if (conn.State == HubConnectionState.Connected)
                    {
                        try { await conn.InvokeAsync("ReportSendResult", payload.MessageLogId, false, (string?)null, "Base64 decode error: " + ex.Message); } catch { }
                    }
                    return;
                }

                var (success, msgId, err) = await _whatsAppService.SendDocumentAsync(payload.MessageLogId, payload.To, payload.Caption, bytes, payload.FileName);
                if (conn.State == HubConnectionState.Connected)
                {
                    try { await conn.InvokeAsync("ReportSendResult", payload.MessageLogId, success, msgId, err); } catch { }
                }
            });

            conn.On("Logout", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded WhatsApp Logout / Unlink.");
                    await _whatsAppService.LogoutAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error unlinking WhatsApp session"); }
            });

            conn.On("UnlinkWhatsApp", async () =>
            {
                try
                {
                    _logger.LogInformation("Cloud Hub commanded UnlinkWhatsApp.");
                    await _whatsAppService.LogoutAsync();
                }
                catch (Exception ex) { _logger.LogError(ex, "Error unlinking WhatsApp session"); }
            });

            conn.Reconnecting += err =>
            {
                CurrentState = "Reconnecting";
                LastError = err?.Message;
                _logger.LogWarning("Cloud Hub connection lost. Reconnecting... {Error}", err?.Message);
                return Task.CompletedTask;
            };

            conn.Reconnected += async _ =>
            {
                CurrentState = "Connected";
                LastError = null;
                _logger.LogInformation("SignalR connection restored to cloud hub.");
                // Always restore printer reporting immediately
                await ReportPrintersAsync();
                if (_config.Mode != WhatsAppMode.Disabled)
                {
                    await PushCurrentWhatsAppStatusAsync();
                }
            };

            conn.Closed += err =>
            {
                CurrentState = "Disconnected";
                LastError = err?.Message;
                _logger.LogWarning("SignalR connection to cloud hub closed. {Error}", err?.Message);
                return Task.CompletedTask;
            };
        }

        private async Task<bool> ReportPrintersAsync()
        {
            if (_connection is not { State: HubConnectionState.Connected }) return false;

            var printers = _printerService.GetInstalledPrinters().ToList();
            var defaultPrinter = _printerService.GetDefaultPrinterName();

            try
            {
                await _connection.InvokeAsync("ReportPrinters", defaultPrinter, printers);
                _logger.LogInformation("Reported {Count} printers to cloud hub. Default: {Default}", printers.Count, defaultPrinter ?? "None");
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to report printers to cloud hub: {Message}", ex.Message);
                return false;
            }
        }

        private async Task OnWhatsAppStatusChangedAsync(WhatsAppStatus status)
        {
            if (_connection is not { State: HubConnectionState.Connected }) return;

            // If WhatsApp is disabled, do NOT spam the server hub with disconnect reports
            if (_config.Mode == WhatsAppMode.Disabled) return;

            try
            {
                switch (status.State)
                {
                    case "PendingQr":
                        if (!string.IsNullOrEmpty(status.QrCodeBase64))
                            await _connection.InvokeAsync("ReportQr", status.QrCodeBase64);
                        break;
                    case "Connected":
                        if (!string.IsNullOrEmpty(status.ConnectedNumber))
                            await _connection.InvokeAsync("ReportConnected", status.ConnectedNumber);
                        break;
                    case "Expired":
                        await _connection.InvokeAsync("ReportExpired");
                        break;
                    case "Disconnected":
                    case "Error":
                        await _connection.InvokeAsync("ReportDisconnected", status.ErrorMessage ?? "WhatsApp disconnected");
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not push WhatsApp status to cloud hub");
            }
        }

        private async Task PushCurrentWhatsAppStatusAsync()
        {
            if (_config.Mode == WhatsAppMode.Disabled) return;

            var status = await _whatsAppService.GetStatusAsync();
            await OnWhatsAppStatusChangedAsync(status);
        }

        /// <summary>
        /// SAFETY GUARD: AllowInvalidHubCertificate only ever takes effect for a loopback HubUrl
        /// (localhost/127.0.0.1/::1). A misconfigured production install pointing at a real hosted
        /// domain will always get full certificate validation, regardless of this setting.
        /// </summary>
        private bool ShouldBypassCertificateValidation()
        {
            if (!_config.AllowInvalidHubCertificate) return false;

            if (!Uri.TryCreate(_config.HubUrl, UriKind.Absolute, out var uri)) return false;

            return uri.IsLoopback; // true for localhost, 127.0.0.1, ::1 — never for a real domain
        }

        private async Task ConnectWithRetryAsync(CancellationToken ct)
        {
            int attempts = 0;
            while (!ct.IsCancellationRequested && _connection!.State != HubConnectionState.Connected)
            {
                try
                {
                    CurrentState = "Connecting";
                    await _connection.StartAsync(ct);
                    CurrentState = "Connected";
                    LastError = null;
                    _logger.LogInformation("✓ Connected to BILLIT cloud hub: {Url}", _config.HubUrl);
                    return;
                }
                catch (Exception ex)
                {
                    CurrentState = "Disconnected";
                    attempts++;
                    var delay = Math.Min(30, (int)Math.Pow(2, Math.Min(attempts, 5)));
                    var (category, detail) = ClassifyConnectionFailure(ex);
                    LastError = $"{category}: {detail}";
                    _logger.LogWarning(
                        "Connecting to cloud hub failed ({Attempt}) [{Category}]: {Detail}. Retrying in {Delay}s.",
                        attempts, category, detail, delay);

                    var delayTask = Task.Delay(TimeSpan.FromSeconds(delay), ct);
                    var signalTask = _reconnectSignal.Reader.WaitToReadAsync(ct).AsTask();
                    var completed = await Task.WhenAny(delayTask, signalTask);
                    if (completed == signalTask && _reconnectSignal.Reader.TryRead(out _))
                    {
                        _logger.LogInformation("Configuration changed during backoff. Retrying connection now...");
                        return; // return so caller can re-initialize with new credentials immediately
                    }
                }
            }
        }

        /// <summary>
        /// Walks the full exception chain to identify WHY the connection failed, instead of the
        /// generic top-level "The SSL connection could not be established" message .NET reports.
        /// This is the difference between a certificate-trust problem (fix: trust the cert on this
        /// machine, or set AllowInvalidHubCertificate for a loopback dev hub), an auth problem (fix:
        /// re-pair to get a fresh ConnectorToken), and the backend simply being offline (fix: nothing
        /// — this is expected and will recover automatically).
        /// </summary>
        private static (string Category, string Detail) ClassifyConnectionFailure(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case AuthenticationException authEx:
                        return ("TLS/Certificate",
                            $"{authEx.Message} — the machine account running this process does not trust the " +
                            "server's TLS certificate. If HubUrl is a local dev cert, install it into the " +
                            "LOCAL MACHINE Trusted Root store (not just the current user's store), since a " +
                            "Windows Service does not use the interactive user's certificate trust. " +
                            "Alternatively, for a loopback HubUrl only, set AllowInvalidHubCertificate=true " +
                            "in connector.config.json.");
                    case SocketException sockEx when sockEx.SocketErrorCode == SocketError.ConnectionRefused:
                        return ("Network", $"{sockEx.Message} — nothing is listening on that host/port. Is the hosted backend running?");
                    case SocketException sockEx:
                        return ("Network", sockEx.Message);
                    case HttpRequestException httpEx when e.InnerException is AuthenticationException:
                        return ("TLS/Certificate", httpEx.Message);
                    case HttpRequestException httpEx:
                        return ("HTTP", httpEx.Message);
                }
            }

            // Fall back to the outermost message but include the full chain so nothing is hidden.
            var chain = string.Join(" -> ", EnumerateChain(ex).Select(e => e.GetType().Name + ": " + e.Message));
            return ("Unclassified", chain);
        }

        private static IEnumerable<Exception> EnumerateChain(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                yield return e;
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            _whatsAppService.StatusChanged -= OnWhatsAppStatusChangedAsync;
            if (_connection != null)
            {
                try { await _connection.DisposeAsync(); } catch { }
            }
            await base.StopAsync(cancellationToken);
        }

        private record SendTextPayload(long MessageLogId, string To, string Message);
        private record SendDocumentPayload(long MessageLogId, string To, string Caption, string FileBase64, string FileName);
        private record PrintDocumentPayload(long PrintJobLogId, string FileName, string? PrinterName, int Copies, string FileBase64, string? PaperSize = "80mm", string? ScaleMode = null);
        private record PrintRawPayload(long? PrintJobLogId, string? PrinterName, string DataBase64);
        private record PrinterActionPayload(string? PrinterName);
    }
}