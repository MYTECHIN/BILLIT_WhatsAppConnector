using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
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

        private readonly PrintedJobStore _printedJobs;

        // WhatsApp work runs on its own lane: SignalR handles one command at a time, so a send
        // that takes a minute would otherwise hold up every receipt behind it.
        private readonly Channel<Func<Task>> _whatsAppWork = Channel.CreateUnbounded<Func<Task>>();

        // Results that could not be delivered because the connection was down.
        private readonly ConcurrentQueue<(string Method, object?[] Args)> _unsentReports = new();
        private readonly SemaphoreSlim _reportGate = new(1, 1);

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
            PrintedJobStore printedJobs,
            ILogger<CloudHubRelay> logger)
        {
            _printedJobs = printedJobs;
            _printerService = printerService;
            _whatsAppService = whatsAppService;
            _config = config;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Subscribe to WhatsApp events so any state changes are reported to the cloud hub
            _whatsAppService.StatusChanged += OnWhatsAppStatusChangedAsync;
            _ = Task.Run(() => RunWhatsAppWorkAsync(stoppingToken), CancellationToken.None);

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

        private int _quickCloses;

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
                    options.ApplicationMaxBufferSize = 10 * 1024 * 1024;
                    options.TransportMaxBufferSize = 10 * 1024 * 1024;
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
                .WithAutomaticReconnect(new KeepTryingPolicy())
                .Build();

            RegisterHubHandlers(_connection);

            await ConnectWithRetryAsync(ct);
            if (_connection.State != HubConnectionState.Connected) return; // new pairing details: start again
            var connectedFor = System.Diagnostics.Stopwatch.StartNew();

            // 1. Report Printers (Guaranteed - Printing is priority 1)
            try
            {
                await ReportPrintersAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Initial printer reporting failed; will retry when requested.");
            }
            await FlushReportsAsync();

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

            // 3. Keep-alive loop. Ends only when the connection is closed for good or the
            //    station is paired again; a short network drop is left to automatic reconnect.
            var repaired = _reconnectSignal.Reader.WaitToReadAsync(ct).AsTask();
            while (!ct.IsCancellationRequested && _connection.State != HubConnectionState.Disconnected)
            {
                try
                {
                    var tick = Task.Delay(TimeSpan.FromMinutes(1), ct);
                    if (await Task.WhenAny(tick, repaired) == repaired)
                    {
                        _reconnectSignal.Reader.TryRead(out _);
                        _logger.LogInformation("Pairing details changed. Reconnecting with the new key...");
                        return;
                    }

                    if (_connection.State == HubConnectionState.Connected)
                    {
                        await _connection.InvokeAsync("Heartbeat", ct);
                        await FlushReportsAsync();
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

            if (!ct.IsCancellationRequested)
            {
                // A server that hangs up straight away (for example on a revoked key) is retried less and less often.
                _quickCloses = connectedFor.Elapsed < TimeSpan.FromSeconds(30) ? _quickCloses + 1 : 0;
                var wait = TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(_quickCloses, 4))));
                if (_quickCloses >= 3)
                    LastError = "The server keeps closing the connection. Check that the setup key is still valid.";
                _logger.LogInformation("Cloud Hub connection closed. Connecting again in {Seconds}s...", wait.TotalSeconds);
                if (await Task.WhenAny(Task.Delay(wait, ct), repaired) == repaired)
                {
                    _reconnectSignal.Reader.TryRead(out _);
                    _quickCloses = 0;
                }
            }
        }

        private sealed class KeepTryingPolicy : IRetryPolicy
        {
            // Never gives up: an internet outage can last hours, and printing must resume on its own.
            public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
                TimeSpan.FromSeconds(Math.Min(30, 2 + retryContext.PreviousRetryCount * 4));
        }

        private async Task RunWhatsAppWorkAsync(CancellationToken ct)
        {
            try
            {
                await foreach (var work in _whatsAppWork.Reader.ReadAllAsync(ct))
                {
                    try { await work(); }
                    catch (Exception ex) { _logger.LogError(ex, "WhatsApp command failed"); }
                }
            }
            catch (OperationCanceledException) { }
        }

        private Task QueueWhatsAppWork(Func<Task> work)
        {
            _whatsAppWork.Writer.TryWrite(work);
            return Task.CompletedTask;
        }

        /// <summary>Delivers a result to the server, holding it until the connection is back.</summary>
        private async Task ReportAsync(string method, params object?[] args)
        {
            _unsentReports.Enqueue((method, args));
            await FlushReportsAsync();
        }

        private async Task FlushReportsAsync()
        {
            await _reportGate.WaitAsync();
            try
            {
                while (_connection is { State: HubConnectionState.Connected } && _unsentReports.TryPeek(out var report))
                {
                    await _connection.InvokeCoreAsync(report.Method, report.Args);
                    _unsentReports.TryDequeue(out _);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Result not delivered yet; it will be sent after reconnecting.");
            }
            finally
            {
                _reportGate.Release();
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

                    var jobKey = PrintedJobStore.KeyFor(_config.ConnectorToken, payload.PrintJobLogId, payload.FileName);
                    if (payload.PrintJobLogId > 0 && _printedJobs.WasPrinted(jobKey))
                    {
                        _logger.LogInformation("Job {Id} already printed here; confirming without printing again.", payload.PrintJobLogId);
                        success = true;
                    }
                    else
                    {
                        var bytes = Convert.FromBase64String(payload.FileBase64);
                        (success, error) = await _printerService.PrintPdfAsync(
                            bytes,
                            payload.PrinterName,
                            payload.Copies <= 0 ? 1 : payload.Copies,
                            payload.PaperSize ?? "80mm",
                            payload.ScaleMode);
                        if (success && payload.PrintJobLogId > 0) _printedJobs.MarkPrinted(jobKey);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Remote print execution failed for Job {Id}", payload.PrintJobLogId);
                    error = ex.Message;
                }

                await ReportAsync("ReportPrintResult", payload.PrintJobLogId, success, error);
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

                if (payload.PrintJobLogId.HasValue)
                {
                    await ReportAsync("ReportPrintResult", payload.PrintJobLogId.Value, success, error);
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
            // Each one is queued and returns at once, so the next print is not kept waiting.

            void OnWhatsApp(string command, Func<Task> action) =>
                conn.On(command, () => QueueWhatsAppWork(async () =>
                {
                    _logger.LogInformation("Cloud Hub commanded {Command}.", command);
                    await action();
                }));

            OnWhatsApp("StartSession", () => _whatsAppService.StartAsync());
            OnWhatsApp("EnableWhatsApp", () => _whatsAppService.StartAsync());
            OnWhatsApp("Disconnect", () => _whatsAppService.DisconnectAsync());
            OnWhatsApp("StopSession", () => _whatsAppService.DisconnectAsync());
            OnWhatsApp("DisableWhatsApp", () => _whatsAppService.DisconnectAsync());
            OnWhatsApp("Logout", () => _whatsAppService.LogoutAsync());
            OnWhatsApp("UnlinkWhatsApp", () => _whatsAppService.LogoutAsync());

            conn.On<SendTextPayload>("SendText", payload => QueueWhatsAppWork(async () =>
            {
                if (_config.Mode == WhatsAppMode.Disabled)
                {
                    _logger.LogWarning("Received SendText from cloud, but WhatsApp is Disabled on this connector station.");
                    await ReportAsync("ReportSendResult", payload.MessageLogId, false, null, "WhatsApp messaging is disabled on this local POS station.");
                    return;
                }

                var (success, msgId, err) = await _whatsAppService.SendTextAsync(payload.MessageLogId, payload.To, payload.Message);
                await ReportAsync("ReportSendResult", payload.MessageLogId, success, msgId, err);
            }));

            conn.On<SendDocumentPayload>("SendDocument", payload => QueueWhatsAppWork(async () =>
            {
                if (_config.Mode == WhatsAppMode.Disabled)
                {
                    _logger.LogWarning("Received SendDocument from cloud, but WhatsApp is Disabled on this connector station.");
                    await ReportAsync("ReportSendResult", payload.MessageLogId, false, null, "WhatsApp messaging is disabled on this local POS station.");
                    return;
                }

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(payload.FileBase64);
                }
                catch (Exception ex)
                {
                    await ReportAsync("ReportSendResult", payload.MessageLogId, false, null, "Base64 decode error: " + ex.Message);
                    return;
                }

                var (success, msgId, err) = await _whatsAppService.SendDocumentAsync(payload.MessageLogId, payload.To, payload.Caption, bytes, payload.FileName);
                await ReportAsync("ReportSendResult", payload.MessageLogId, success, msgId, err);
            }));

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
                await FlushReportsAsync();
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
        /// SAFETY GUARD: AllowInvalidHubCertificate only ever takes effect in Development, for a loopback HubUrl
        /// (localhost/127.0.0.1/::1). A misconfigured production install pointing at a real hosted
        /// domain will always get full certificate validation, regardless of this setting.
        /// </summary>
        private bool ShouldBypassCertificateValidation()
        {
            if (!AgentEnvironment.IsDevelopment || !_config.AllowInvalidHubCertificate) return false;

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