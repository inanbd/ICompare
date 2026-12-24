using System.Diagnostics;
using ICompare.Core;
using ICompare.Core.Folders;

/// <summary>Compares and synchronises two generated trees with 100 files per folder, of which 1% differ.</summary>
internal static class FolderBench
{
    public static async Task RunAsync(int files)
    {
        string folder = Directory.CreateTempSubdirectory("icompare-bench").FullName;
        try
        {
            string left = Path.Combine(folder, "left"), right = Path.Combine(folder, "right");
            Parallel.For(0, (files + 99) / 100, i =>
            {
                string path = Path.Combine($"part{i / 1000}", $"group{i / 30 % 40}", $"folder{i}");
                var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                foreach (string root in new[] { left, right })
                {
                    Directory.CreateDirectory(Path.Combine(root, path));
                    for (int j = 0; j < 100; j++)
                    {
                        string file = Path.Combine(root, path, $"file number {j}.txt");
                        bool differs = j == i % 100 && root == right;
                        File.WriteAllText(file, differs ? "changed " : "contents");
                        File.SetLastWriteTimeUtc(file, date.AddMinutes(differs ? 5 : 0));
                    }
                }
            });

            long before = GC.GetTotalMemory(forceFullCollection: true);
            var watch = Stopwatch.StartNew();
            var session = await FolderCompareSession.OpenAsync(left, right, FolderCompareOptions.Default);
            Console.WriteLine($"folders, {files:N0} files on each side");
            Report("list and pair", watch);
            await session.CompareContentsAsync();
            Report($"read {session.Root.GetCount(ItemStatus.LeftNewer) + session.Root.GetCount(ItemStatus.RightNewer):N0} files with other dates", watch);
            Console.WriteLine($"  memory             {(GC.GetTotalMemory(forceFullCollection: true) - before) / 1e6:F0} MB");

            watch.Restart();
            var browser = new FolderBrowser(session);
            browser.ExpandAll();
            Report($"open all {browser.Rows.Count:N0} rows", watch);
            browser.SelectAll();
            var plan = FolderPlan.Copy(browser.GetSelectedItems(), CompareSide.Right);
            Report("select all and plan", watch);
            var result = await session.RunAsync(plan, new NoRecycleBin());
            Report($"copy {result.Copied:N0} files", watch);

            session = await FolderCompareSession.OpenAsync(left, right, new FolderCompareOptions { Mode = FolderCompareMode.Contents });
            Report("list again", watch);
            await session.CompareContentsAsync();
            Report($"read all files, {session.Root.GetCount(ItemStatus.Same):N0} same", watch);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void Report(string step, Stopwatch watch)
    {
        Console.WriteLine($"  {watch.Elapsed.TotalSeconds,6:F2} s  {step}");
        watch.Restart();
    }

    private sealed class NoRecycleBin : IRecycleBin
    {
        public bool IsAvailable(string folder) => false;

        public void Recycle(IReadOnlyList<string> paths) => throw new NotSupportedException();

        public IReadOnlyList<PlanProblem> Restore(IReadOnlyCollection<RecycledItem> items) => throw new NotSupportedException();
    }
}
