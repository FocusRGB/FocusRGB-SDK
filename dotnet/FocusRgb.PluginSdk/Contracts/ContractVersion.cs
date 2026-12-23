namespace FocusRgb.Contracts
{
    /// <summary>
    /// Version of the plugin protocol defined by FocusRGB tag spec-v1.8.0. The host and a plugin
    /// must share the major version; a plugin may report a lower minor version.
    /// </summary>
    public static class ContractVersion
    {
        public const int Major = 1;
        public const int Minor = 8;

        /// <summary>Protocol 1.3 was withdrawn and cannot be negotiated.</summary>
        public static bool IsSupported(string version) => version is "1.0" or "1.1" or "1.2" or "1.4" or "1.5" or "1.6" or "1.7" or "1.8";

        /// <summary>Wire form sent in the <c>initialize</c> handshake, e.g. "1.8".</summary>
        public static string Current => $"{Major}.{Minor}";
    }
}
