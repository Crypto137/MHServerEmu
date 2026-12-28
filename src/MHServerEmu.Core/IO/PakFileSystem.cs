using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;

namespace MHServerEmu.Core.IO
{
    public enum PakFileId
    {
        Default,        // mu_cdata.sip
        Calligraphy,    // Introduced in 1.31, in versions prior to that everything is stored in a single pak
        Patch,          // Custom pak file that overrides normal paks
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
            Path.Combine(PakDirectory, "Calligraphy.sip"),
            Path.Combine(PakDirectory, "patch.sip"),
        ];

        private static readonly Logger Logger = LogManager.CreateLogger();

        private readonly List<PakFile> _onDiskDb = new();

        public static PakFileSystem Instance { get; } = new();

        private PakFileSystem() { }

        /// <summary>
        /// Loads and initializes pak files from disk.
        /// </summary>
        public bool Configure()
        {
            if (!Verify.IsTrue(_onDiskDb.Count == 0)) return false;

            for (int i = 0; i < PakFilePaths.Length; i++)
            {
                string filePath = PakFilePaths[i];

                if (File.Exists(filePath) == false)
                {
                    if (i < (int)PakFileId.Patch)
                    {
                        Logger.Fatal($"mu_cdata.sip and/or Calligraphy.sip are missing! Make sure you copied these files to {PakDirectory}.");
                        return false;
                    }

                    continue;
                }

                PakFile pakFile = new(filePath);
                _onDiskDb.Add(pakFile);
                pakFile.LoadPakFile();

                Logger.Info($"Loaded {pakFile.Count} entries from {pakFile}");
            }

            return true;
        }

        /// <summary>
        /// Retrieves mod time for a file stored in pak.
        /// Returns <see langword="false"/> if file is not found.
        /// </summary>
        public bool GetModTime(string filePath, out TimeSpan modTime, int pakId)
        {
            modTime = default;

            int diskDbCount = _onDiskDb.Count;
            if (!Verify.IsTrue(pakId >= 0 && pakId < diskDbCount, $"pak id {pakId} not in bounds [0, {diskDbCount})"))
                return false;

            if (_onDiskDb[pakId].GetFileModTimeInPak(filePath, out int modTimeInt) == false)
                return false;

            modTime = TimeSpan.FromSeconds(modTimeInt);
            return true;
        }

        /// <summary>
        /// Returns a <see cref="Stream"/> of decompressed pak data from the specified pak file.
        /// </summary>
        public Stream LoadFromPak(string filePath, int pakId)
        {
            int patchPakId = (int)PakFileId.Patch;
            if (patchPakId < _onDiskDb.Count && GetModTime(filePath, out _, patchPakId))
            {
                Logger.Trace($"Loading patched file (fname = {filePath})");
                pakId = patchPakId;
            }

            int diskDbCount = _onDiskDb.Count;
            if (!Verify.IsTrue(pakId >= 0 && pakId < diskDbCount, $"pak id {pakId} not in bounds [0, {diskDbCount})"))
                return null;

            return _onDiskDb[pakId].LoadFileDataInPak(filePath);
        }

        /// <summary>
        /// Returns an <see cref="IEnumerable{T}"/> collection of resource file paths with the specified prefix.
        /// </summary>
        public bool GetResourceFiles(string prefix, List<string> pakResources)
        {
            // NOTE: the client code iterates through all paks rather than just going straight for the default one like we do.
            _onDiskDb[(int)PakFileId.Default].GetFilesFromPak(prefix, pakResources);
            return true;
        }

        /// <summary>
        /// Adds hashes for all loaded pak files to the provided <see cref="List{T}"/>.
        /// </summary>
        public void GetPakHashes(List<uint> hashes)
        {
            foreach (PakFile pakFile in _onDiskDb)
                hashes.Add(pakFile.Hash);
        }
    }
}
