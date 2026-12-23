using System.Diagnostics;
using ICompare.Core.Binary;

/// <summary>Times a byte by byte comparison of two generated files.</summary>
internal static class HexBench
{
    public static async Task RunAsync(string kind, long size)
    {
        string folder = Directory.CreateTempSubdirectory("icompare-bench").FullName;
        try
        {
            string left = Path.Combine(folder, "left.bin"), right = Path.Combine(folder, "right.bin");
            Generate(kind, size, left, right);

            var watch = Stopwatch.StartNew();
            using var session = await BinaryCompareSession.OpenAsync(left, right);
            double open = watch.Elapsed.TotalSeconds;

            watch.Restart();
            var random = new Random(1);
            for (int i = 0; i < 1000; i++) session.GetRow(random.NextInt64(session.Rows.RowCount));
            double read = watch.Elapsed.TotalMilliseconds;

            watch.Restart();
            await session.FindAsync(BytePattern.FromText("this text does not exist")!, backwards: false);
            double search = watch.Elapsed.TotalSeconds;

            watch.Restart();
            session.SetRows(16, showsOnlyDifferences: true);
            double filter = watch.Elapsed.TotalMilliseconds;

            long managed = GC.GetTotalMemory(forceFullCollection: true);
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"{kind}, {size / 1e6:N0} MB, {session.Diff.Hunks.Length:N0} differences, {session.Diff.Hunks.Sum(hunk => hunk.CellCount):N0} bytes in them");
            Console.WriteLine($"  open and compare   {open:F2} s");
            Console.WriteLine($"  1,000 random rows  {read:F1} ms");
            Console.WriteLine($"  search both files  {search:F2} s");
            Console.WriteLine($"  only differences   {filter:F1} ms");
            Console.WriteLine($"  memory             {managed / 1e6:N0} MB held, {process.PeakWorkingSet64 / 1e6:N0} MB peak");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void Generate(string kind, long size, string left, string right)
    {
        const int blockSize = 1024 * 1024;
        var random = new Random(42);
        var block = new byte[blockSize];
        using var leftFile = File.Create(left);
        using var rightFile = File.Create(right);
        for (long written = 0; written < size; written += blockSize)
        {
            random.NextBytes(block);
            leftFile.Write(block);
            if (kind == "unrelated")
            {
                random.NextBytes(block);
            }
            else if (kind == "patched" || kind == "dense")
            {
                for (int i = 0; i < (kind == "dense" ? 10_000 : 3); i++) block[random.Next(blockSize)] ^= 0xFF;
            }
            else
            {
                // Three bytes more or less in every block.
                int position = random.Next(blockSize - 10);
                rightFile.Write(block, 0, position);
                if (random.Next(2) == 0) rightFile.Write([1, 2, 3]);
                else position += 3;
                rightFile.Write(block, position, blockSize - position);
                continue;
            }

            rightFile.Write(block);
        }
    }
}
