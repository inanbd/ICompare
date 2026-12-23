using System.Diagnostics;
using System.Text;
using ICompare.Core;
using ICompare.Core.Editing;
using ICompare.Core.Merge;

/// <summary>Times a merge of three generated log files.</summary>
internal static class MergeBench
{
    /// <param name="distance">Both sides change one line out of this many. One in four of these is a conflict.</param>
    public static async Task RunAsync(int megabytes, int distance)
    {
        string folder = Directory.CreateTempSubdirectory("icompare-bench").FullName;
        try
        {
            string[] paths = [.. new[] { "left", "base", "right" }.Select(name => Path.Combine(folder, name + ".log"))];
            var writers = paths.Select(path => new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20)).ToArray();
            long length = 0;
            for (int i = 0; length < megabytes * 1024L * 1024; i++)
            {
                string line = $"2026-01-01 12:00:00.{i % 1000:000} INFO  [worker-{i % 16}] Processed request {i} in {i * 7919L % 1000} ms";
                length += line.Length + 1;
                writers[0].Write(i % distance == 0 ? $"{line} left\n" : $"{line}\n");
                writers[1].Write($"{line}\n");
                writers[2].Write((i + i / distance % 4 * 3) % distance == 0 ? $"{line} right\n" : $"{line}\n");
            }

            foreach (var writer in writers) writer.Dispose();

            var watch = Stopwatch.StartNew();
            using var session = await MergeSession.OpenAsync(paths[0], paths[1], paths[2], Path.Combine(folder, "result.log"));
            double open = watch.Elapsed.TotalSeconds;
            int hunks = session.Hunks.Length, conflicts = session.OpenCount;
            long managed = GC.GetTotalMemory(forceFullCollection: true);

            var times = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                watch.Restart();
                session.Take(session.FindOpen(-1, 1), MergeChoice.LeftThenRight);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            double take = times.Order().ElementAt(times.Count / 2);
            times.Clear();
            int target = session.Result.LineCount / 2;
            for (int i = 0; i < 20; i++)
            {
                watch.Restart();
                session.ReplaceText(new TextSelection(CompareSide.Result, new TextPosition(target, i)), "x", EditKind.Typing);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            double type = times.Order().ElementAt(times.Count / 2);
            watch.Restart();
            await session.SaveAsync();
            double saveWithMarkers = watch.Elapsed.TotalSeconds;
            watch.Restart();
            session.TakeForOpen(MergeChoice.Left);
            double takeAll = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            await session.SaveAsync();
            Console.WriteLine($"merge: 3 x {megabytes} MB, {session.Base.LineCount:N0} lines, {hunks:N0} changes, {conflicts:N0} conflicts");
            Console.WriteLine($"  open {open:0.00} s, take {take:0.0} ms, type {type:0.0} ms, take all {takeAll:0} ms");
            Console.WriteLine($"  save {watch.Elapsed.TotalSeconds:0.00} s, with markers {saveWithMarkers:0.00} s, managed memory {managed / 1048576.0:0} MB");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
