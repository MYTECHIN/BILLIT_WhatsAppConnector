using System.Text.Json;
using System.Text.Json.Serialization;
using BILLIT.WhatsAppConnector.Services;
using BILLIT.WhatsAppConnector.Services.WhatsApp;
using Serilog;

namespace BILLIT.WhatsAppConnector
{
    public class ConnectorConfig
    {
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WhatsAppMode Mode { get; set; } = WhatsAppMode.Disabled;

        [JsonIgnore]
        public bool IsWhatsAppActive => Mode != WhatsAppMode.Disabled;

        public string HubUrl { get; set; } = AgentEnvironment.DefaultHubUrl;
        public string ConnectorToken { get; set; } = string.Empty;

        // Meta WhatsApp Business Cloud API Settings
        public string? CloudApiPhoneNumberId { get; set; }
        public string? CloudApiAccessToken { get; set; }
        public string? CloudApiBusinessAccountId { get; set; }

        // Local Printing & Server Settings
        public string? SumatraPdfPath { get; set; }
        public string? NodeExecutablePath { get; set; }
        public int Port { get; set; } = 5050;

        /// <summary>
        /// When true, skips TLS certificate validation for the Cloud Hub connection.
        /// SAFETY: this is only ever honored in Development and when HubUrl points at localhost/127.0.0.1 (see
        /// CloudHubRelay.ShouldBypassCertificateValidation). It exists to unblock local development against
        /// an untrusted ASP.NET Core dev certificate when the connector runs as LocalSystem (which does
        /// not trust the interactive user's per-user dev cert store). It is never honored for a
        /// non-loopback HubUrl, so it cannot silently weaken a production connection.
        /// Default: false. Never set this to true for a production/hosted HubUrl.
        /// </summary>
        public bool AllowInvalidHubCertificate { get; set; } = false;

        public static string ConfigFilePath => AppPaths.ConfigFilePath;

        public static bool Exists()
        {
            return File.Exists(ConfigFilePath);
        }

        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        private static readonly object SaveLock = new();

        /// <summary>Writes the settings with the secrets encrypted. Returns false when that failed.</summary>
        public bool Save()
        {
            try
            {
                var onDisk = (ConnectorConfig)MemberwiseClone();
                onDisk.ConnectorToken = SecretProtector.Protect(ConnectorToken) ?? "";
                onDisk.CloudApiAccessToken = SecretProtector.Protect(CloudApiAccessToken);

                lock (SaveLock)
                {
                    // Write beside the file, then swap, so a power cut cannot leave half a file behind.
                    var temp = ConfigFilePath + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(onDisk, WriteOptions));
                    File.Move(temp, ConfigFilePath, overwrite: true);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not save settings to {Path}", ConfigFilePath);
                return false;
            }
        }

        public static ConnectorConfig Load()
        {
            if (!Exists())
            {
                var created = new ConnectorConfig
                {
                    Mode = WhatsAppMode.LocalBridge,
                    AllowInvalidHubCertificate = AgentEnvironment.IsDevelopment
                };
                created.Save();
                return created;
            }

            ConnectorConfig config;
            try
            {
                config = JsonSerializer.Deserialize<ConnectorConfig>(File.ReadAllText(ConfigFilePath), ReadOptions)
                    ?? throw new JsonException("The file is empty.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Could not read {Path}. Using defaults; the old file is kept as .invalid", ConfigFilePath);
                try { File.Copy(ConfigFilePath, ConfigFilePath + ".invalid", overwrite: true); } catch { }
                return new ConnectorConfig { Mode = WhatsAppMode.LocalBridge };
            }

            // Files from older versions hold the secrets in plain text; encrypt them now.
            var hasPlainSecrets =
                (!string.IsNullOrEmpty(config.ConnectorToken) && !SecretProtector.IsProtected(config.ConnectorToken))
                || (!string.IsNullOrEmpty(config.CloudApiAccessToken) && !SecretProtector.IsProtected(config.CloudApiAccessToken));

            var token = SecretProtector.Unprotect(config.ConnectorToken);
            if (token is null) Log.Warning("The pairing token was saved on another PC and cannot be used. Pair this PC again.");
            config.ConnectorToken = token ?? "";
            config.CloudApiAccessToken = SecretProtector.Unprotect(config.CloudApiAccessToken);

            if (string.IsNullOrWhiteSpace(config.HubUrl)) config.HubUrl = AgentEnvironment.DefaultHubUrl;
            if (hasPlainSecrets && OperatingSystem.IsWindows()) config.Save();

            // Not saved: the file stays as it was until this PC is paired again.
            if (AgentEnvironment.HubUrlProblem(config.HubUrl) is { } problem)
            {
                Log.Warning("Ignoring saved server {Url}: {Problem} Pair this PC again.", config.HubUrl, problem);
                config.HubUrl = AgentEnvironment.DefaultHubUrl;
                config.ConnectorToken = "";
            }

            return config;
        }

        public static (string? HubUrl, string? Token) TryParseSetupKey(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return (null, null);
            var trimmed = input.Trim();

            if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("data", out var data))
                    {
                        var t = data.TryGetProperty("connectorToken", out var dt) ? dt.GetString() : null;
                        var h = data.TryGetProperty("hubUrl", out var dh) ? dh.GetString() : null;
                        return (h, t);
                    }

                    var token = root.TryGetProperty("connectorToken", out var rt) ? rt.GetString() : null;
                    var hub = root.TryGetProperty("hubUrl", out var rh) ? rh.GetString() : null;
                    return (hub, token);
                }
                catch { }
            }

            // If not JSON, treat input directly as connector token
            return (null, trimmed);
        }

        public bool IsCloudHubConfigured()
        {
            return !string.IsNullOrWhiteSpace(HubUrl) && !string.IsNullOrWhiteSpace(ConnectorToken);
        }

        /// <summary>
        /// Interactive setup for terminal use (only runs if `--setup` flag is passed).
        /// Never called automatically in service mode.
        /// </summary>
        public static async Task RunInteractiveSetupAsync()
        {
            await Task.Yield();
            Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
            Console.WriteLine("║            BILLIT DEVICE AGENT — INTERACTIVE SETUP               ║");
            Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
            Console.WriteLine();
            Console.WriteLine("Select setup mode:");
            Console.WriteLine("  1. Connect to BILLIT Cloud (Pair Shop with Hub)");
            Console.WriteLine("  2. Configure Official Meta WhatsApp Cloud API");
            Console.WriteLine("  3. Run Printing-Only Mode (Offline / No WhatsApp)");
            Console.Write("\nChoice (1-3) [Default 1]: ");

            var choice = Console.ReadLine()?.Trim();
            if (choice == "3")
            {
                var cfg = Load();
                cfg.Mode = WhatsAppMode.Disabled;
                cfg.Save();
                Console.WriteLine("✓ Configured in Printing-Only Mode.");
                return;
            }

            if (choice == "2")
            {
                var cfg = Load();
                cfg.Mode = WhatsAppMode.CloudApi;
                Console.Write("Enter Meta Phone Number ID: ");
                cfg.CloudApiPhoneNumberId = Console.ReadLine()?.Trim();
                Console.Write("Enter Meta Permanent Access Token: ");
                cfg.CloudApiAccessToken = Console.ReadLine()?.Trim();
                cfg.Save();
                Console.WriteLine("✓ Meta WhatsApp Cloud API credentials saved.");
                return;
            }

            // Mode 1: Cloud Hub Pairing (via Setup Key from BILLIT UI or manual entry)
            Console.WriteLine("\nPair with BILLIT Cloud Hub:");
            Console.WriteLine("In BILLIT UI Settings -> WhatsApp Settings -> click 'Generate Connector Setup Key'.");
            Console.Write("\nPaste Setup Key JSON or press Enter to input manually: ");
            var input = Console.ReadLine()?.Trim();

            var (parsedHub, parsedToken) = TryParseSetupKey(input ?? "");
            var hubUrl = parsedHub ?? "";
            var token = parsedToken ?? "";

            if (string.IsNullOrWhiteSpace(token))
            {
                Console.Write("Enter Connector Token: ");
                token = Console.ReadLine()?.Trim() ?? "";
            }

            if (string.IsNullOrWhiteSpace(hubUrl))
            {
                Console.Write($"Enter Hub URL [Default {AgentEnvironment.DefaultHubUrl}]: ");
                hubUrl = Console.ReadLine()?.Trim() ?? "";
                if (hubUrl.Length == 0) hubUrl = AgentEnvironment.DefaultHubUrl;
            }

            if (AgentEnvironment.HubUrlProblem(hubUrl) is { } problem)
            {
                Console.WriteLine($"\n  ERROR: {problem}");
                return;
            }

            if (!string.IsNullOrWhiteSpace(hubUrl) && !string.IsNullOrWhiteSpace(token))
            {
                var cfg = Load();
                cfg.HubUrl = hubUrl;
                cfg.ConnectorToken = token;
                cfg.Mode = WhatsAppMode.LocalBridge;
                if (!cfg.Save())
                {
                    Console.WriteLine($"\n  ERROR: Could not write {ConfigFilePath}. Run this as administrator.");
                    return;
                }

                Console.WriteLine("\n  ✓ Pairing configuration saved successfully!");
                Console.WriteLine($"  ✓ Config file: {ConfigFilePath}");
                Console.WriteLine("  Restart the service to use it (--stop, then --start).");
            }
            else
            {
                Console.WriteLine("\n  ERROR: Both Hub URL and Connector Token are required.");
            }
        }
    }
}