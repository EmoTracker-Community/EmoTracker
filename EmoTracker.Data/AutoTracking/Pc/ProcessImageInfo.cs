namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// Path and version resource of a process image. <see cref="FileVersion"/>
    /// is the string Windows shows as File version, the same value as
    /// <see cref="System.Diagnostics.FileVersionInfo.FileVersion"/>.
    /// </summary>
    public sealed class ProcessImageInfo
    {
        public ProcessImageInfo(string filePath, string directory, string fileVersion, string productVersion, string productName)
        {
            FilePath = filePath;
            Directory = directory;
            FileVersion = fileVersion;
            ProductVersion = productVersion;
            ProductName = productName;
        }

        /// <summary>Full path of the executable, for example <c>C:\Games\Game.exe</c>.</summary>
        public string FilePath { get; }

        /// <summary>Directory that contains <see cref="FilePath"/>, with no trailing slash.</summary>
        public string Directory { get; }

        /// <summary>File version from the executable's version resource. Null when the resource cannot be read.</summary>
        public string FileVersion { get; }

        /// <summary>Product version from the version resource. Null when it cannot be read.</summary>
        public string ProductVersion { get; }

        /// <summary>Product name from the version resource. Null when it cannot be read.</summary>
        public string ProductName { get; }
    }
}
