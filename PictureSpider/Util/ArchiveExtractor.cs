using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace PictureSpider
{
    public static class ArchiveExtractor
    {
        public const long MaxArchiveBytes = 2048L * 1024 * 1024;
        private const int MaxEntryCount = 2000;
        private const long MaxSingleFileBytes = 256L * 1024 * 1024;
        private const long MaxExtractedBytes = 4096L * 1024 * 1024;
        private const int MaxCompressionRatio = 200;
        private const string CompleteMarker = ".picturespider-complete";
        internal static readonly Encoding LegacyArchiveEncoding = CodePagesEncodingProvider.Instance
            .GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        // flatFileName非空时，按原路径排序，以“页号_文件名.扩展名”平铺到目标目录。
        public static async Task<(bool success, List<(string path, string directory)> files)> ExtractFiles(string archivePath, string destinationDirectory,
            Func<string, bool> fileFilter, CancellationToken cancellationToken = default, string flatFileName = null,
            bool requireImagesOnly = false, Func<string, bool> excludeFile = null)
        {
            string stagingRoot = null;
            try
            {
                ArgumentNullException.ThrowIfNull(fileFilter);

                if (flatFileName != null && (String.IsNullOrWhiteSpace(flatFileName)
                    || flatFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    throw new ArgumentException("Invalid flat file name.", nameof(flatFileName));
                if (flatFileName == null && File.Exists(Path.Combine(destinationDirectory, CompleteMarker)))
                    return (true, Directory.GetFiles(destinationDirectory, "*",
                        new EnumerationOptions { RecurseSubdirectories = true })
                        .Select(file => (file, relative: Path.GetRelativePath(destinationDirectory, file)))
                        .Where(x => fileFilter(x.relative) && excludeFile?.Invoke(x.relative) != true)
                        .Select(x => (x.file, Path.GetDirectoryName(x.relative))).ToList());
                if (!File.Exists(archivePath))
                    throw new FileNotFoundException("Archive file does not exist.", archivePath);
                if (flatFileName == null && Directory.Exists(destinationDirectory))
                    throw new IOException("Incomplete archive extraction directory already exists.");
                var archiveLength = new FileInfo(archivePath).Length;
                if (archiveLength <= 0 || archiveLength > MaxArchiveBytes)
                    throw new InvalidDataException("Archive size is outside the configured limit.");
                long extractionLimit = Math.Min(MaxExtractedBytes, archiveLength * MaxCompressionRatio);

                var destinationRoot = Path.GetFullPath(destinationDirectory);
                stagingRoot = destinationRoot + ".extracting-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(stagingRoot);
                var extractedFiles = new List<string>();
                bool hasExcludedFiles = false;
                var destinationPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long declaredTotal = 0, actualTotal = 0;
                var options = new ReaderOptions { ArchiveEncoding = new ArchiveEncoding { Default = LegacyArchiveEncoding } };
                using var archive = String.Equals(Path.GetExtension(archivePath), ".7z", StringComparison.OrdinalIgnoreCase)
                    ? ArchiveFactory.OpenArchive(archivePath, options) : null;
                using var reader = archive?.ExtractAllEntries() ?? ReaderFactory.OpenReader(archivePath, options);
                int entryCount = 0;
                while (reader.MoveToNextEntry())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++entryCount > MaxEntryCount)
                        throw new InvalidDataException("Archive contains too many entries.");
                    var entry = reader.Entry;
                    if (entry.IsDirectory)
                        continue;
                    bool skipEntry = requireImagesOnly && string.Equals(Path.GetExtension(entry.Key), ".txt", StringComparison.OrdinalIgnoreCase);
                    if (!fileFilter(entry.Key) && !skipEntry)
                    {
                        if (requireImagesOnly)
                            throw new InvalidDataException("Image archive contains a non-image file.");
                        continue;
                    }
                    if (!String.IsNullOrEmpty(entry.LinkTarget) || entry.IsEncrypted || entry.IsSplitAfter)
                        throw new InvalidDataException("Archive entry type is not supported.");
                    if (entry.Size < 0 || entry.CompressedSize < 0 || entry.Size > MaxSingleFileBytes)
                        throw new InvalidDataException("Archive entry exceeds the single-file size limit.");
                    declaredTotal = checked(declaredTotal + entry.Size);
                    if (declaredTotal > extractionLimit)
                        throw new InvalidDataException("Archive exceeds the total extracted size limit.");
                    var destinationPath = GetSafeDestinationPath(stagingRoot, entry.Key);
                    if (!destinationPaths.Add(destinationPath))
                        throw new InvalidDataException("Archive contains duplicate destination paths.");
                    if (skipEntry)
                        continue;
                    if (excludeFile?.Invoke(entry.Key) == true)
                    {
                        hasExcludedFiles = true;
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
                    long written = 0;
                    using (var input = reader.OpenEntryStream())
                    using (var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        while (true)
                        {
                            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                            if (read == 0)
                                break;
                            written = checked(written + read);
                            actualTotal = checked(actualTotal + read);
                            if (written > MaxSingleFileBytes || actualTotal > extractionLimit)
                                throw new InvalidDataException("Archive exceeded the extraction size limit.");
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        }
                    }
                    if (entry.Size > 0 && written != entry.Size)
                        throw new InvalidDataException("Archive entry length does not match the directory entry.");
                    extractedFiles.Add(destinationPath);
                }
                if (extractedFiles.Count == 0 && !hasExcludedFiles)
                    throw new InvalidDataException("Archive does not contain supported files.");
                if (flatFileName != null)
                {
                    extractedFiles.Sort(StringComparer.OrdinalIgnoreCase);
                    var targets = extractedFiles.Select((file, index) => (
                        path: GetSafeDestinationPath(destinationRoot, $"{index + 1}_{flatFileName}{Path.GetExtension(file)}"),
                        directory: Path.GetDirectoryName(Path.GetRelativePath(stagingRoot, file)))).ToList();
                    Directory.CreateDirectory(destinationRoot);
                    for (int i = 0; i < extractedFiles.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // 重试使用相同的目标文件名，不依赖上次部分移动后的目录内容。
                        File.Move(extractedFiles[i], targets[i].path, true);
                    }
                    Directory.Delete(stagingRoot, true);
                    return (true, targets);
                }
                await File.WriteAllTextAsync(Path.Combine(stagingRoot, CompleteMarker), DateTime.UtcNow.ToString("O"), cancellationToken);
                Directory.Move(stagingRoot, destinationRoot);
                return (true, extractedFiles.Select(x => Path.GetRelativePath(stagingRoot, x))
                    .Select(file => (Path.Combine(destinationRoot, file), Path.GetDirectoryName(file))).ToList());
            }
            catch (Exception e)
            {
                if (!String.IsNullOrEmpty(stagingRoot) && Directory.Exists(stagingRoot))
                {
                    try
                    {
                        Directory.Delete(stagingRoot, true);
                    }
                    catch (Exception cleanupException)
                    {
                        Console.Error.WriteLine($"[ArchiveExtractor] Failed to remove extraction directory: {cleanupException.Message}");
                    }
                }
                Console.Error.WriteLine($"[ArchiveExtractor] Failed to extract {archivePath}: {e.Message}");
                return (false, null);
            }
        }

        private static string GetSafeDestinationPath(string root, string entryName)
        {
            if (String.IsNullOrWhiteSpace(entryName) || Path.IsPathRooted(entryName) || entryName.Contains(':') || entryName.Contains('\0'))
                throw new InvalidDataException("Invalid archive entry path.");
            var normalized = entryName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            foreach (var part in normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "." || part == ".." || part != part.TrimEnd(' ', '.'))
                    throw new InvalidDataException("Invalid archive entry path segment.");
                if (ReservedNames.Contains(Path.GetFileNameWithoutExtension(part)))
                    throw new InvalidDataException("Reserved Windows file name in archive.");
            }
            var fullRoot = Path.GetFullPath(root);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
                fullRoot += Path.DirectorySeparatorChar;
            var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, normalized));
            if (!destinationPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive entry points outside the extraction directory.");
            return destinationPath;
        }
    }
}
