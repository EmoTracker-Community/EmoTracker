using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using System;
using System.Collections.Generic;

namespace EmoTracker.Data
{
    public interface IGamePackage
    {
        string DisplayName { get; }

        string UniqueID { get; }

        string Game { get; }

        string GameVariant { get; }

        GamePlatform Platform { get; }

        string Author { get; }

        Version Version { get; }

        Version LayoutEngineVersion { get; }

        bool FlaggedAsUnsafe { get; }

        IReadOnlyList<string> AutoTrackerProviders { get; }

        /// <summary>
        /// One executable a PC pack attaches to. Comes from manifest
        /// <c>process_name</c>, or from <c>memory.json</c> when that file
        /// names exactly one executable. Null when the pack names several
        /// or names none. <see cref="ProcessNames"/> is the full list.
        /// </summary>
        string ProcessName { get; }

        /// <summary>
        /// Executables a PC pack attaches to. Manifest <c>process_name</c>
        /// is this list when it is set. Otherwise the list is
        /// <c>memory.json</c> <c>processes</c>, plus <c>process</c> when
        /// that string is also set. Empty when the pack names none.
        /// </summary>
        IReadOnlyList<string> ProcessNames { get; }

        /// <summary>
        /// Named values from the pack's <c>memory.json</c>. Null when the
        /// pack has no memory map.
        /// </summary>
        PcMemoryMap MemoryMap { get; }

        IGamePackageSource Source { get; }

        IEnumerable<IGamePackageVariant> AvailableVariants { get; }

        IGamePackageVariant FindVariant(string uid);

        string OverridePath { get; }

        /// <summary>
        /// Open <paramref name="path"/> from the pack, optionally with
        /// variant-aware resolution. Pass the active <see cref="IGamePackageVariant"/>
        /// for the calling context (typically the
        /// <see cref="Sessions.PackageInstance.ActiveVariant"/> of the
        /// state on whose behalf the open runs); pass null for non-variant
        /// resolution. Resolution order: variant override path → variant
        /// base path → pack override path → pack base path.
        /// </summary>
        System.IO.Stream Open(string path, IGamePackageVariant variant = null, bool ignoreVariants = false, bool ignoreOverrides = false);

        /// <summary>Like <see cref="Open"/> but only checks existence.</summary>
        bool Exists(string path, IGamePackageVariant variant = null, bool ignoreVariants = false, bool ignoreOverrides = false);

        void ExportUserOverride(string filename);

        void ResetUserOverrides();
    }

    public interface IGamePackageVariant
    {
        string UniqueID { get; }

        string DisplayName { get; }

        IGamePackage Package { get; }
    }
}
