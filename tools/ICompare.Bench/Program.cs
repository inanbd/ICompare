// Times a comparison of two generated files.
// Usage: ICompare.Bench <scenario> [size in MB] [ignore]
//   edits      log file with 1,000 scattered changes
//   rewritten  every third line changed
//   repeated   both files made of 50 distinct lines in random order (worst case)
//   ignore     compare without regard to case and whitespace
// Times a comparison of two generated folder trees.
// Usage: ICompare.Bench folders [files per side]
// Times a 3-way merge of generated files, with a change every so many lines.
// Usage: ICompare.Bench merge [size in MB] [lines between changes]
// Times a byte by byte comparison of generated binary files.
// Usage: ICompare.Bench hex [shifted|patched|dense|unrelated] [size in MB]
// Times a comparison of generated CSV files.
// Usage: ICompare.Bench table [order|key|times|quotes] [size in MB]
using System.Diagnostics;
using System.Text;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Editing;

string scenario = args.ElementAtOrDefault(0) ?? "edits";
if (scenario == "folders")
{
    await FolderBench.RunAsync(int.Parse(args.ElementAtOrDefault(1) ?? "100000"));
    return;
}

if (scenario == "merge")
{
    await MergeBench.RunAsync(int.Parse(args.ElementAtOrDefault(1) ?? "300"), int.Parse(args.ElementAtOrDefault(2) ?? "3000"));
    return;
}

if (scenario == "table")
{
    await TableBench.RunAsync(args.ElementAtOrDefault(1) ?? "order", int.Parse(args.ElementAtOrDefault(2) ?? "300"));
    return;
}

if (scenario == "hex")
{
    await HexBench.RunAsync(args.ElementAtOrDefault(1) ?? "shifted", long.Parse(args.ElementAtOrDefault(2) ?? "1024") * 1024 * 1024);
    return;
}

long size = long.Parse(args.ElementAtOrDefault(1) ?? "1024") * 1024 * 1024;
var options = args.Contains("ignore")
    ? new CompareOptions { IgnoreCase = true, Whitespace = WhitespaceMode.IgnoreAmount }
    : CompareOptions.Default;

string folder = Directory.CreateTempSubdirectory("icompare-bench").FullName;
try
{
    string left = Path.Combine(folder, "left.log"), right = Path.Combine(folder, "right.log");
    Generate(left, right);

    var watch = Stopwatch.StartNew();
    using var session = await TextCompareSession.OpenAsync(left, right, options);
    double open = watch.Elapsed.TotalSeconds;

    watch.Restart();
    var random = new Random(1);
    for (int i = 0; i < 1000; i++)
    {
        var row = session.Rows[random.NextInt64(session.Rows.RowCount)];
        if (row.LeftLine >= 0) session.Left.GetLineText(row.LeftLine);
        if (row.RightLine >= 0) session.Right.GetLineText(row.RightLine);
    }

    double read = watch.Elapsed.TotalMilliseconds;
    int hunks = session.Diff.Hunks.Length;
    long managed = GC.GetTotalMemory(forceFullCollection: true);

    // Typing in the middle of the file, one character at a time.
    var editor = new TextEditor(session);
    editor.GoToRow(session.Rows.RowCount / 2);
    double slowest = 0;
    bool typed = false;
    for (int i = 0; i < 50; i++)
    {
        watch.Restart();
        editor.Type("x");
        slowest = Math.Max(slowest, watch.Elapsed.TotalMilliseconds);
        typed = session.CanUndo;
    }

    watch.Restart();
    await session.RefineAsync();
    double refine = watch.Elapsed.TotalSeconds;
    if (typed) await session.UndoAsync();

    watch.Restart();
    var found = await TextSearch.FindAllAsync(session.Right, new SearchQuery("STATUS 500"));
    double search = watch.Elapsed.TotalSeconds;

    watch.Restart();
    session.ShowsOnlyDifferences = true;
    double filter = watch.Elapsed.TotalMilliseconds;
    session.ShowsOnlyDifferences = false;

    watch.Restart();
    if (hunks > 0) session.CopyHunk(hunks / 2, CompareSide.Right);
    double copy = watch.Elapsed.TotalMilliseconds;

    watch.Restart();
    await session.SaveAsync(CompareSide.Right);
    double save = watch.Elapsed.TotalSeconds;

    using var process = Process.GetCurrentProcess();
    Console.WriteLine($"{scenario}, {session.Left.LineCount:N0} lines, {hunks:N0} differences");
    Console.WriteLine($"  open and compare   {open:F2} s");
    Console.WriteLine($"  1,000 random rows  {read:F1} ms");
    Console.WriteLine($"  copy one hunk      {copy:F1} ms");
    Console.WriteLine(typed
        ? $"  type a character   {slowest:F1} ms at worst, then {refine:F2} s in the background"
        : "  type a character   not allowed in files of this size");
    Console.WriteLine($"  find all           {search:F2} s, {found.Matches.Count:N0} matches");
    Console.WriteLine($"  only differences   {filter:F1} ms");
    Console.WriteLine($"  save               {save:F2} s");
    Console.WriteLine($"  memory             {managed / 1e6:N0} MB held, {process.PeakWorkingSet64 / 1e6:N0} MB peak");
}
finally
{
    Directory.Delete(folder, recursive: true);
}

void Generate(string left, string right)
{
    var random = new Random(42);
    using var leftWriter = new StreamWriter(left, false, new UTF8Encoding(false), 1 << 20);
    using var rightWriter = new StreamWriter(right, false, new UTF8Encoding(false), 1 << 20);
    long expectedLines = size / 100;
    int editEvery = (int)Math.Max(1, expectedLines / 1000);
    long written = 0;
    for (int line = 0; written < size; line++)
    {
        if (scenario == "repeated")
        {
            leftWriter.WriteLine(Repeated(random.Next(50)));
            rightWriter.WriteLine(Repeated(random.Next(50)));
            written += 40;
            continue;
        }

        string text = $"2026-01-01 12:00:00.000 INFO  [worker-{random.Next(64):D2}] request {line:D10} took {random.Next(10000):D5} ms, status 200";
        written += text.Length + 1;
        leftWriter.WriteLine(text);
        bool edit = scenario == "rewritten" ? line % 3 == 0 : random.Next(editEvery) == 0;
        if (!edit) rightWriter.WriteLine(text);
        else if (random.Next(3) is var kind && kind == 0) rightWriter.WriteLine(text.Replace("200", "500"));
        else if (kind == 1) rightWriter.WriteLine(text + Environment.NewLine + "    inserted line " + line);
    }

    static string Repeated(int n) => $"    some repeated line of text number {n:D2}";
}
