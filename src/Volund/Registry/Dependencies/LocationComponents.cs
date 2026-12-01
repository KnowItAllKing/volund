using System;

namespace Volund.Registry.Dependencies
{
    internal static class LocationComponents
    {
        private static readonly Need[] Optional = { Need.Optional(ServiceCatalog.Bodies), Need.Optional(ServiceCatalog.LooseBodies),
            Need.Optional(ServiceCatalog.SurfaceFootprints) };

        internal static readonly TypeDependency LodFade = Declare.Type("body.location-lod-fade",
            "Recognise the component that fades renderers on fixed location geometry.",
            Assemblies.Valheim, "LodFadeInOut", Optional);
        internal static readonly TypeDependency AssetHolder = Declare.Type("body.location-asset-holder",
            "Recognise the component that retains assets for a location or dungeon instance.",
            "SoftReferenceableAssets", "SoftReferenceableAssets.ReferenceHolder", Optional);

        internal static bool Allows(Type actual) =>
            actual != null && (ReferenceEquals(actual, LodFade.Resolved) || ReferenceEquals(actual, AssetHolder.Resolved));
    }
}
