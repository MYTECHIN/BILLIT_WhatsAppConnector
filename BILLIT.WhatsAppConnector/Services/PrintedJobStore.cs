using System.Text;
using System.Text.Json;

namespace BILLIT.WhatsAppConnector.Services
{
    /// <summary>
    /// Remembers which cloud print jobs already came out of the printer. If the internet drops
    /// (or this service restarts) before the server hears "printed", the server sends the job
    /// again; this is what stops the customer getting two receipts. Kept on disk for a day.
    /// </summary>
    public class PrintedJobStore
    {
        private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

        private readonly object _gate = new();
        private readonly string _path;
        private readonly ILogger<PrintedJobStore> _logger;
        private readonly Dictionary<string, DateTime> _printed = new();

        public PrintedJobStore(ILogger<PrintedJobStore> logger)
        {
            _logger = logger;
            _path = Path.Combine(AppPaths.DataDirectory, "printed-jobs.json");

            try
            {
                if (File.Exists(_path))
                {
                    var saved = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(_path));
                    if (saved != null)
                        foreach (var entry in saved) _printed[entry.Key] = entry.Value;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the printed-job history; starting empty.");
            }
        }

        /// <summary>
        /// Job ids are numbered per shop, so the key includes the shop from the pairing token.
        /// </summary>
        public static string KeyFor(string connectorToken, long printJobLogId, string fileName) =>
            $"{ShopIdFrom(connectorToken)}|{printJobLogId}|{fileName}";

        public bool WasPrinted(string key)
        {
            lock (_gate)
            {
                return _printed.TryGetValue(key, out var at) && at > DateTime.UtcNow - Retention;
            }
        }

        public void MarkPrinted(string key)
        {
            lock (_gate)
            {
                _printed[key] = DateTime.UtcNow;
                var expired = _printed.Where(p => p.Value <= DateTime.UtcNow - Retention).Select(p => p.Key).ToList();
                foreach (var old in expired) _printed.Remove(old);

                try
                {
                    File.WriteAllText(_path, JsonSerializer.Serialize(_printed));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not save the printed-job history.");
                }
            }
        }

        private static string ShopIdFrom(string token)
        {
            try
            {
                var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                return doc.RootElement.GetProperty("master_shop_id").ToString();
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
