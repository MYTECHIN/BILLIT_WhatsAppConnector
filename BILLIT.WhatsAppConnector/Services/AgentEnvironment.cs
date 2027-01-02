namespace BILLIT.WhatsAppConnector.Services
{
    /// <summary>
    /// The one place that decides what differs between a developer's PC and a shop's PC.
    /// Development applies only when ASPNETCORE_ENVIRONMENT (or DOTNET_ENVIRONMENT) says so, which
    /// Properties/launchSettings.json does for F5 and "dotnet run". An installed agent is Production.
    /// </summary>
    public static class AgentEnvironment
    {
        public const string ProductionHubUrl = "https://biservices.mytechin.com/hubs/whatsapp-connector";
        public const string DevelopmentHubUrl = "https://localhost:7237/hubs/whatsapp-connector";

        private static readonly string[] BillitDomains = { "bistore.online", "mytechin.com" };

        public static bool IsDevelopment { get; } = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"),
            "Development", StringComparison.OrdinalIgnoreCase);

        public static string Name => IsDevelopment ? "Development" : "Production";

        public static string DefaultHubUrl => IsDevelopment ? DevelopmentHubUrl : ProductionHubUrl;

        public static string ConfigTemplateName =>
            IsDevelopment ? "connector.config.Development.json" : "connector.config.json";

        /// <summary>
        /// Returns why this server address may not be used, or null when it is fine. The pairing token
        /// is sent to this address, so a shop PC only ever talks to a real host over HTTPS.
        /// </summary>
        public static string? HubUrlProblem(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return "The server address is not a valid URL.";
            if (IsDevelopment) return null;
            if (uri.Scheme != "https") return "The server address must start with https://.";
            if (uri.IsLoopback) return "This setup key is for a development server (localhost). Generate a key from the live BILLIT portal.";
            return null;
        }

        /// <summary>Which web pages may use this agent: our sites over HTTPS, and its own control panel.</summary>
        public static bool IsAllowedOrigin(string origin, int agentPort)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;

            // Development also allows any local port, for the Angular dev server.
            if (uri.Host is "localhost" or "127.0.0.1")
                return IsDevelopment || uri.Port == agentPort;

            return uri.Scheme == "https" && BillitDomains.Any(domain =>
                uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
        }
    }
}
