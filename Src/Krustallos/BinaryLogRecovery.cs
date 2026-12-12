using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Firefly.Streaming;

namespace Krustallos
{
    public sealed class BinaryLogRecoveryResult
    {
        public String SelectedFile;
        public String[] BootFiles;
        public int AppliedTransactions;
        public bool BadTail;
    }

    public static class BinaryLogRecovery
    {
        public static BinaryLogRecoveryResult Recover(String DatabasePath, Tuple<UInt64, UInt64> Hashes, ChangeSerializerRegistry Registry, Action<String> Warning)
        {
            DatabasePath = Path.GetFullPath(DatabasePath);
            if (File.Exists(DatabasePath + ".new"))
            {
                throw new IOException("PendingSnapshot: " + DatabasePath + ".new");
            }
            var Pattern = new Regex("^" + Regex.Escape(Path.GetFileName(DatabasePath)) + @"\.\d{14}-\d+\.binlog$", RegexOptions.CultureInvariant);
            var Files = Directory.EnumerateFiles(Path.GetDirectoryName(DatabasePath), Path.GetFileName(DatabasePath) + ".*.binlog")
                .Where(p => Pattern.IsMatch(Path.GetFileName(p))).OrderByDescending(File.GetLastWriteTimeUtc).ThenByDescending(p => p, StringComparer.Ordinal).ToArray();
            var Result = new BinaryLogRecoveryResult
            {
                BootFiles = Files
            };
            foreach (var FilePath in Files)
            {
                using (var Stream = Streams.OpenReadable(FilePath))
                {
                    if (Stream.Length < 28)
                    {
                        if (Warning != null)
                        {
                            Warning("Incomplete binlog header: " + FilePath);
                        }
                        continue;
                    }
                    if (!BinaryLogFormat.ReadHeader(Stream, Hashes.Item1, Hashes.Item2))
                    {
                        continue;
                    }
                    Result.SelectedFile = FilePath;
                    while (true)
                    {
                        var Offset = Stream.Position;
                        bool BadTail;
                        var Transaction = BinaryLogFormat.ReadTransaction(Stream, out BadTail);
                        if (Transaction == null)
                        {
                            Result.BadTail = BadTail;
                            if (BadTail && Warning != null)
                            {
                                Warning("Bad binlog tail: " + FilePath + " at byte " + Offset + "; recovered " + Result.AppliedTransactions + " transactions.");
                            }
                            break;
                        }
                        Registry.Apply(Transaction);
                        Result.AppliedTransactions += 1;
                    }
                    break; // Matching files are alternative streams, not additive.
                }
            }
            return Result;
        }
    }
}
