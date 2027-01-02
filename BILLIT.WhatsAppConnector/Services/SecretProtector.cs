using System.Security.Cryptography;
using System.Text;

namespace BILLIT.WhatsAppConnector.Services
{
    /// <summary>
    /// Encrypts secrets in connector.config.json with Windows DPAPI, so a copied file is useless on
    /// another PC. Machine scope is needed because an administrator may run --setup while the service
    /// runs as LocalSystem; the folder permissions set by --install keep other local users out.
    /// </summary>
    public static class SecretProtector
    {
        private const string Prefix = "dpapi:";

        public static bool IsProtected(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

        public static string? Protect(string? value)
        {
            if (string.IsNullOrEmpty(value) || IsProtected(value) || !OperatingSystem.IsWindows()) return value;
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.LocalMachine);
            return Prefix + Convert.ToBase64String(encrypted);
        }

        /// <summary>Returns plain values unchanged, and null when the value was encrypted on another PC.</summary>
        public static string? Unprotect(string? value)
        {
            if (!IsProtected(value)) return value;
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                var encrypted = Convert.FromBase64String(value![Prefix.Length..]);
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return null;
            }
        }
    }
}
