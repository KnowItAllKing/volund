namespace Volund
{
    /// <summary>
    /// Volund's plugin identity. THE ONLY PLACE the plugin GUID is written: everything else (the BepInPlugin
    /// attribute, <see cref="Api.PluginGuid"/>) refers to these constants.
    /// </summary>
    internal static class PluginIdentity
    {
        /// <summary>
        /// The publisher's id (knowitallking) and the library's name. Consumers depend on this id through
        /// <c>[BepInDependency(Volund.Api.PluginGuid)]</c>, so it never changes again. A build whose id starts with
        /// <see cref="PlaceholderPrefix"/> still cannot be packaged (<c>volund-check release-guard</c>).
        /// </summary>
        internal const string Guid = "knowitallking.volund";

        /// <summary>Ids starting with this are placeholders that must not ship.</summary>
        internal const string PlaceholderPrefix = "placeholder.";

        internal const string Name = "Volund";
        internal const string Version = "0.7.0";
    }
}
