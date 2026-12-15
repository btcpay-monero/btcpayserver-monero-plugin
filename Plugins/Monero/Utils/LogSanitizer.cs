namespace BTCPayServer.Plugins.Monero.Utils;

internal static class LogSanitizer
{
    public static string Sanitize(string value) =>
        value?.Replace("\r", string.Empty).Replace("\n", string.Empty) ?? string.Empty;
}