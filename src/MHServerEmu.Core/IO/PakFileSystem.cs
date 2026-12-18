using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;

namespace MHServerEmu.Core.IO
{
    public enum PakFileId
    {
        Default,        // mu_cdata.sip
        Calligraphy,    // Introduced in 1.31, in versions prior to that everything is stored in a single pak
    }

    /// <summary>
    /// A singleton that loads and provides access to pak data files.
    /// </summary>
    public class PakFileSystem
    {
        private static readonly string PakDirectory = Path.Combine(FileHelper.DataDirectory, "Game");
        private static readonly string[] PakFilePaths =
        [
            Path.Combine(PakDirectory, "mu_cdata.sip"),
            Path.Combine(PakDirectory, "Calligraphy.sip")
        ];

        private static readonly Logger Logger = LogManager.CreateLogger();

        private readonly PakFile[] _paks = new PakFile[PakFilePaths.Length];

        public static PakFileSystem Instance { get; } = new();

        private PakFileSystem() { }

        /// <summary>
        /// Loads and initializes pak files from disk.
        /// </summary>
        public bool Initialize()
        {
            for (int i = 0; i < PakFilePaths.Length; i++)
            {
                string filePath = PakFilePaths[i];

                if (File.Exists(filePath) == false)
                {
                    Logger.Fatal($"mu_cdata.sip and/or Calligraphy.sip are missing! Make sure you copied these files to {PakDirectory}.");
                    return false;
                }

                _paks[i] = new PakFile(filePath);
                Logger.Info($"Loaded {_paks[i].Count} entries from {Path.GetFileName(filePath)}");
            }

            return true;
        }

        /// <summary>
        /// Returns a <see cref="Stream"/> of decompressed pak data from the specified pak file.
        /// </summary>
        public Stream LoadFromPak(string filePath, int pakId)
        {
            int diskDbCount = _paks.Length;
            if (!Verify.IsTrue(pakId >= 0 && pakId < diskDbCount, $"pak id {pakId} not in bounds [0, {diskDbCount})"))
                return null;

            return _paks[pakId].LoadFileDataInPak(filePath);
        }

        /// <summary>
        /// Returns an <see cref="IEnumerable{T}"/> collection of resource file paths with the specified prefix.
        /// </summary>
        public bool GetResourceFiles(string prefix, List<string> pakResources)
        {
            // NOTE: the client code iterates through all paks rather than just going straight for the default one like we do.
            _paks[(int)PakFileId.Default].GetFilesFromPak(prefix, pakResources);
            return true;
        }
    }
}
