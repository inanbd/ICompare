using System.Diagnostics;
using System.Text;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Tables;

/// <summary>Times comparisons of generated CSV files.</summary>
internal static class TableBench
{
    public static async Task RunAsync(string scenario, int megabytes)
    {
        string folder = Directory.CreateTempSubdirectory("icompare-bench").FullName;
        try
        {
            string left = Path.Combine(folder, "left.csv"), right = Path.Combine(folder, "right.csv");
            int rows = Write(left, megabytes, 0, scenario);
            Write(right, megabytes, 1, scenario);
            Console.WriteLine($"{rows:N0} rows, {scenario}");

            var options = new TableOptions { Keys = scenario == "key" ? ["Id"] : [] };
            long before = GC.GetTotalMemory(true);
            var watch = Stopwatch.StartNew();
            using var session = await TableCompareSession.OpenAsync(left, right, options);
            Console.WriteLine($"Open and compare: {watch.Elapsed.TotalSeconds:N2} s, {session.Diff.ChangedCount:N0} changed, {session.Diff.LeftOnlyCount:N0} left only, {session.Diff.RightOnlyCount:N0} right only");
            Console.WriteLine($"Memory held: {(GC.GetTotalMemory(true) - before) / 1e6:N0} MB, highest: {Process.GetCurrentProcess().PeakWorkingSet64 / 1e6:N0} MB");

            watch.Restart();
            var random = new Random(1);
            for (int i = 0; i < 1000; i++) session.GetRow(random.NextInt64(session.Rows.RowCount));
            Console.WriteLine($"1,000 random rows: {watch.Elapsed.TotalMilliseconds:N0} ms");
            watch.Restart();
            var found = await session.FindAllAsync(new SearchQuery("customer 77777"));
            Console.WriteLine($"Search: {watch.Elapsed.TotalSeconds:N2} s, {found.Count:N0} cells");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static int Write(string path, int megabytes, int version, string scenario)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
        writer.Write("Id,Name,City,Date,Amount,Note\n");
        long size = megabytes * 1_000_000L;
        int rows = 0;
        for (long written = 0; written < size; rows++)
        {
            // The right file has some rows with other values, some missing ones, and in one scenario another order.
            int id = scenario == "key" && version == 1 ? rows ^ 0x3FF : rows;
            if (version == 1 && id % 10_007 == 5) continue;
            string time = scenario == "times" && version == 1 ? "2026-02-02" : "2026-01-01";
            string note = scenario == "quotes" ? $"\"first line\nsecond, line {id % 100}\"" : $"note {id % 100}";
            string row = $"{id},customer {id * 7919L % 1_000_003},city {id % 1000},{time},{(id * 31L + (version == 1 && id % 5003 == 0 ? 1 : 0)) % 100_000 / 100.0:0.00},{note}\n";
            writer.Write(row);
            written += row.Length;
        }

        return rows;
    }
}
