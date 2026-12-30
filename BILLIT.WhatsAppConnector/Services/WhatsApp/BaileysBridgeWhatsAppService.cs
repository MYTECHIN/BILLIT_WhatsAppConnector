using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace BILLIT.WhatsAppConnector.Services.WhatsApp
{
    public class BaileysBridgeWhatsAppService : IWhatsAppService, IDisposable
    {
        private readonly ILogger<BaileysBridgeWhatsAppService> _logger;
        private readonly string _sessionDir;
        private readonly string _bridgeExecutablePath;
        private readonly ConnectorConfig _connectorConfig;
        private Process? _bridgeProcess;
        private readonly SemaphoreSlim _processLock = new(1, 1);

        private readonly ConcurrentDictionary<long, TaskCompletionSource<(bool Success, string? MessageId, string? Error)>> _pendingSends = new();

        private const int MaxAutoRestartsInWindow = 3;
        private static readonly TimeSpan AutoRestartWindow = TimeSpan.FromMinutes(10);
        private readonly Queue<DateTime> _autoRestartTimestamps = new();

        // True once we ask the bridge to stop, so its exit is not treated as a crash.
        private volatile bool _stopRequested;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public WhatsAppMode Mode => WhatsAppMode.LocalBridge;
        public string State { get; private set; } = "Disconnected";
        public string? ConnectedNumber { get; private set; }
        public string? QrCodeBase64 { get; private set; }
        public string? ErrorMessage { get; private set; }

        public event Func<WhatsAppStatus, Task>? StatusChanged;

        public BaileysBridgeWhatsAppService(ILogger<BaileysBridgeWhatsAppService> logger, IConfiguration config, ConnectorConfig connectorConfig)
        {
            _logger = logger;
            _sessionDir = AppPaths.SessionDirectory;
            _bridgeExecutablePath = AppPaths.ResolveBridgeScriptPath(config["Connector:BridgeScriptPath"]);
            _connectorConfig = connectorConfig;
        }

        public Task<WhatsAppStatus> GetStatusAsync()
        {
            return Task.FromResult(new WhatsAppStatus(
                Mode: WhatsAppMode.LocalBridge,
                State: State,
                ConnectedNumber: ConnectedNumber,
                QrCodeBase64: QrCodeBase64,
                ErrorMessage: ErrorMessage
            ));
        }

        private bool HasExistingSessionFiles()
        {
            if (!Directory.Exists(_sessionDir)) return false;
            return File.Exists(Path.Combine(_sessionDir, "creds.json"));
        }

        public Task StartAsync()
        {
            lock (_autoRestartTimestamps) _autoRestartTimestamps.Clear(); // asked for by a person: fresh allowance
            _stopRequested = false;
            return LaunchBridgeAsync();
        }

        private async Task LaunchBridgeAsync()
        {
            await _processLock.WaitAsync();
            try
            {
                ErrorMessage = null;

                if (_bridgeProcess is { HasExited: false })
                {
                    _logger.LogInformation("Baileys bridge process is already running.");
                    return;
                }

                if (!File.Exists(_bridgeExecutablePath))
                {
                    ErrorMessage = $"Bridge script not found at '{_bridgeExecutablePath}'.";
                    State = "Error";
                    await NotifyStatusChangedAsync();
                    return;
                }

                var nodeExecutable = AppPaths.ResolveNodeExecutablePath(_connectorConfig.NodeExecutablePath);
                _logger.LogInformation("Launching Baileys bridge using Node: '{Node}'", nodeExecutable);

                if (!File.Exists(nodeExecutable) && !nodeExecutable.Equals("node", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Resolved Node path '{Node}' does not exist on disk. If this station's Node.js install " +
                        "is not at a default location, set \"NodeExecutablePath\" explicitly in connector.config.json.",
                        nodeExecutable);
                }

                _bridgeProcess = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = nodeExecutable,
                        Arguments = $"\"{_bridgeExecutablePath}\" --session-dir=\"{_sessionDir}\"",
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    },
                    EnableRaisingEvents = true
                };

                _bridgeProcess.OutputDataReceived += (_, e) => _ = OnBridgeMessageAsync(e.Data);
                _bridgeProcess.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        _logger.LogWarning("[bridge] {Line}", e.Data);
                    }
                };

                var launched = _bridgeProcess;
                launched.Exited += async (_, _) =>
                {
                    _logger.LogWarning("Baileys bridge process exited.");
                    State = "Disconnected";
                    ConnectedNumber = null;
                    QrCodeBase64 = null;
                    await NotifyStatusChangedAsync();
                    if (!_stopRequested && ReferenceEquals(launched, _bridgeProcess)) HandleAutoRestart();
                };

                try
                {
                    _bridgeProcess.Start();
                    _bridgeProcess.BeginOutputReadLine();
                    _bridgeProcess.BeginErrorReadLine();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to launch Node.js process for Baileys bridge. Is Node.js installed in PATH?");
                    ErrorMessage = "Node.js executable could not be started. Ensure Node.js is installed on this PC.";
                    State = "Error";
                    await NotifyStatusChangedAsync();
                    return;
                }

                if (HasExistingSessionFiles())
                {
                    _logger.LogInformation("Found existing session creds — bridge will attempt auto-resume.");
                }

                await SendToBridgeAsync(new { cmd = "start" });
            }
            finally
            {
                _processLock.Release();
            }
        }

        public async Task DisconnectAsync()
        {
            _stopRequested = true;
            await _processLock.WaitAsync();
            try
            {
                if (_bridgeProcess is { HasExited: false })
                {
                    try { await SendToBridgeAsync(new { cmd = "end" }); } catch { }

                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await _bridgeProcess.WaitForExitAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            _bridgeProcess.Kill(entireProcessTree: true);
                            _bridgeProcess.WaitForExit(2000);
                        }
                        catch { }
                    }
                }

                State = "Disconnected";
                ConnectedNumber = null;
                QrCodeBase64 = null;
                ErrorMessage = null;
                await NotifyStatusChangedAsync();
            }
            finally
            {
                _processLock.Release();
            }
        }

        public async Task LogoutAsync()
        {
            await _processLock.WaitAsync();
            try
            {
                _logger.LogInformation("Unlinking WhatsApp session and resetting credentials...");
                if (_bridgeProcess is { HasExited: false })
                {
                    try { await SendToBridgeAsync(new { cmd = "logout" }); } catch { }
                    await Task.Delay(1000);
                }

                ClearSessionFiles();
                State = "Disconnected";
                ConnectedNumber = null;
                QrCodeBase64 = null;
                ErrorMessage = "WhatsApp unlinked. Launching fresh session for new pairing...";
                await NotifyStatusChangedAsync();
            }
            finally
            {
                _processLock.Release();
            }

            // Immediately launch fresh bridge to display new QR code
            await StartAsync();
        }

        private async Task<string?> EnsureConnectedForSendAsync(TimeSpan maxWait)
        {
            var deadline = DateTime.UtcNow + maxWait;
            while (DateTime.UtcNow < deadline)
            {
                if (State == "Connected" && _bridgeProcess is { HasExited: false })
                    return null;

                // Wait briefly when Baileys is mid-handshake or recovering from a transient 428/515 reconnect.
                if (State is "Starting" or "Reconnecting" && _bridgeProcess is { HasExited: false })
                {
                    await Task.Delay(250);
                    continue;
                }

                break;
            }

            if (State == "Connected" && _bridgeProcess is { HasExited: false })
                return null;

            return $"WhatsApp is not connected (current state: {State}).";
        }

        public async Task<(bool Success, string? MessageId, string? Error)> SendTextAsync(long messageLogId, string to, string message)
        {
            var notReady = await EnsureConnectedForSendAsync(TimeSpan.FromSeconds(10));
            if (notReady != null)
            {
                _logger.LogWarning("SendText {LogId} to {To} aborted: {Error}", messageLogId, to, notReady);
                return (false, null, notReady);
            }

            var tcs = new TaskCompletionSource<(bool, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingSends[messageLogId] = tcs;

            try
            {
                await SendToBridgeAsync(new { cmd = "send-text", messageLogId, to, message });

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                cts.Token.Register(() => tcs.TrySetResult((false, null, "Timed out waiting for WhatsApp bridge response.")));

                var result = await tcs.Task;
                _logger.LogInformation("WhatsApp SendText {LogId} to {To}: Success={Success}, MsgId={MsgId}, Error={Error}",
                    messageLogId, to, result.Item1, result.Item2, result.Item3);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send text message {LogId}", messageLogId);
                return (false, null, ex.Message);
            }
            finally
            {
                _pendingSends.TryRemove(messageLogId, out _);
            }
        }

        public async Task<(bool Success, string? MessageId, string? Error)> SendDocumentAsync(long messageLogId, string to, string caption, byte[] fileBytes, string fileName)
        {
            var notReady = await EnsureConnectedForSendAsync(TimeSpan.FromSeconds(10));
            if (notReady != null)
            {
                _logger.LogWarning("SendDocument {LogId} ({File}) to {To} aborted: {Error}", messageLogId, fileName, to, notReady);
                return (false, null, notReady);
            }

            var tcs = new TaskCompletionSource<(bool, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingSends[messageLogId] = tcs;

            try
            {
                await SendToBridgeAsync(new
                {
                    cmd = "send-document",
                    messageLogId,
                    to,
                    caption,
                    fileName,
                    fileBase64 = Convert.ToBase64String(fileBytes)
                });

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                cts.Token.Register(() => tcs.TrySetResult((false, null, "Timed out waiting for document transmission.")));

                var result = await tcs.Task;
                _logger.LogInformation("WhatsApp SendDocument {LogId} ({File}) to {To}: Success={Success}, MsgId={MsgId}, Error={Error}",
                    messageLogId, fileName, to, result.Item1, result.Item2, result.Item3);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send document {LogId}", messageLogId);
                return (false, null, ex.Message);
            }
            finally
            {
                _pendingSends.TryRemove(messageLogId, out _);
            }
        }

        private async Task SendToBridgeAsync(object payload)
        {
            if (_bridgeProcess is not { HasExited: false })
            {
                throw new InvalidOperationException("Bridge process is not running.");
            }

            var json = JsonSerializer.Serialize(payload);
            await _writeLock.WaitAsync();
            try
            {
                await _bridgeProcess.StandardInput.WriteLineAsync(json);
                await _bridgeProcess.StandardInput.FlushAsync();
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task OnBridgeMessageAsync(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;

            // Defense in depth: our bridge script's own protocol output is always a single-line,
            // brace-balanced JSON object written via sendJson(). Some Baileys/libsignal
            // dependencies call console.info/console.warn directly (bypassing our injected pino
            // logger) and dump multi-line debug objects straight to stdout — e.g. libsignal-node's
            // session_record.js logging "Opening session:"/"Closing session:" with the raw session
            // object. The bridge script filters that at the source now, but we still guard here so
            // a stray line from any future dependency can never spam warnings or get treated as a
            // dropped protocol message. A real event line always starts with '{' and ends with '}'.
            var trimmed = line.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
            {
                _logger.LogDebug("Ignoring non-protocol bridge stdout line: {Line}", trimmed);
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("event", out var evtProp)) return;
                var evt = evtProp.GetString();

                switch (evt)
                {
                    case "qr":
                        State = "PendingQr";
                        QrCodeBase64 = doc.RootElement.GetProperty("qrBase64").GetString();
                        ErrorMessage = null;
                        await NotifyStatusChangedAsync();
                        break;

                    case "connected":
                        State = "Connected";
                        ConnectedNumber = doc.RootElement.GetProperty("number").GetString();
                        QrCodeBase64 = null;
                        ErrorMessage = null;
                        lock (_autoRestartTimestamps) _autoRestartTimestamps.Clear();
                        await NotifyStatusChangedAsync();
                        break;

                    case "disconnected":
                        // Connection was interrupted (network hiccup, restartRequired 515, etc.).
                        // Bridge will auto-reconnect using existing session credentials!
                        State = "Reconnecting";
                        var reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : "Reconnecting...";
                        ErrorMessage = reason;
                        await NotifyStatusChangedAsync();
                        break;

                    case "logged_out":
                    case "expired":
                        // True logout: user unlinked WhatsApp from their phone or clicked Logout
                        _logger.LogWarning("WhatsApp session was unlinked from phone.");
                        State = "Disconnected";
                        QrCodeBase64 = null;
                        ConnectedNumber = null;
                        ErrorMessage = "WhatsApp session unlinked. Scan new QR code to pair.";
                        ClearSessionFiles();
                        await NotifyStatusChangedAsync();
                        break;

                    case "send-result":
                        if (doc.RootElement.TryGetProperty("messageLogId", out var idProp))
                        {
                            var id = idProp.GetInt64();
                            var success = doc.RootElement.GetProperty("success").GetBoolean();
                            var messageId = doc.RootElement.TryGetProperty("messageId", out var mid) ? mid.GetString() : null;
                            var error = doc.RootElement.TryGetProperty("error", out var er) ? er.GetString() : null;

                            if (_pendingSends.TryGetValue(id, out var tcs))
                            {
                                tcs.TrySetResult((success, messageId, error));
                            }
                        }
                        break;

                    case "error":
                        var msg = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : "Unknown error";
                        _logger.LogWarning("Bridge reported error: {Message}", msg);
                        ErrorMessage = msg;
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse bridge output: {Line}", line);
            }
        }

        private void ClearSessionFiles()
        {
            try
            {
                if (Directory.Exists(_sessionDir))
                {
                    _logger.LogInformation("Clearing Baileys session files from '{Dir}'...", _sessionDir);
                    foreach (var file in Directory.GetFiles(_sessionDir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear session files");
            }
        }

        /// <summary>Restarts a crashed bridge, at most a few times so a broken install does not loop.</summary>
        private void HandleAutoRestart()
        {
            int attempt;
            lock (_autoRestartTimestamps)
            {
                while (_autoRestartTimestamps.Count > 0 && DateTime.UtcNow - _autoRestartTimestamps.Peek() > AutoRestartWindow)
                {
                    _autoRestartTimestamps.Dequeue();
                }

                if (_autoRestartTimestamps.Count >= MaxAutoRestartsInWindow)
                {
                    attempt = 0;
                }
                else
                {
                    _autoRestartTimestamps.Enqueue(DateTime.UtcNow);
                    attempt = _autoRestartTimestamps.Count;
                }
            }

            if (attempt == 0)
            {
                _logger.LogWarning("WhatsApp bridge crashed {Max} times in {Window} mins. Auto-restart stopped.",
                    MaxAutoRestartsInWindow, AutoRestartWindow.TotalMinutes);
                ErrorMessage = "WhatsApp stopped unexpectedly several times. Please click Reconnect from settings.";
                State = "Error";
                _ = NotifyStatusChangedAsync();
                return;
            }

            _logger.LogWarning("WhatsApp bridge stopped unexpectedly. Restart attempt {Attempt}/{Max} in 5s.",
                attempt, MaxAutoRestartsInWindow);
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                if (!_stopRequested) await LaunchBridgeAsync();
            });
        }

        private async Task NotifyStatusChangedAsync()
        {
            if (StatusChanged != null)
            {
                try
                {
                    var status = await GetStatusAsync();
                    await StatusChanged.Invoke(status);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _stopRequested = true;
            try
            {
                if (_bridgeProcess is { HasExited: false })
                {
                    _bridgeProcess.Kill(entireProcessTree: true);
                    _bridgeProcess.Dispose();
                }
            }
            catch { }
            _processLock.Dispose();
        }
    }
}