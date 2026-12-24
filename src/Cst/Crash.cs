using System.Diagnostics;
using System.Text;

namespace Cst;

/// <summary>
/// Last line of defence: an exception nothing caught (also one thrown on a background thread, e.g. the progress bar
/// redraw while memory runs out) ends the process. Started from Explorer, the console window then closes at once and
/// the error is lost. The handler writes the details to cst-crash-*.log and, in an interactive console, waits for a key.
/// </summary>
public static class Crash
{
    private static int _installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception ex) return;
            var path = Report(ex, "unhandled");
            Tell(ex, path);
            if (!ConsoleHost.IsChild && Ui.UiInput.IsInteractive()) ConsoleHost.WaitForKey();
        };
    }

    /// <summary>Folder of the crash files: next to the settings when known, else next to cst, else the temp folder.</summary>
    public static string? Folder { get; set; }

    /// <summary>Writes the exception with memory figures to cst-crash-&lt;time&gt;.log. Never throws; null when nothing was written.</summary>
    public static string? Report(Exception ex, string where)
    {
        var text = new StringBuilder();
        try
        {
            text.AppendLine($"cst {typeof(Crash).Assembly.GetName().Version} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · {where}");
            text.AppendLine($"OS: {Environment.OSVersion}, 64-bit process: {Environment.Is64BitProcess}, CPUs: {Environment.ProcessorCount}");
            text.AppendLine(Memory());
            text.AppendLine();
            text.AppendLine(ex.ToString());
        }
        catch { /* out of memory while formatting: write what there is */ }

        foreach (var dir in new[] { Folder, AppContext.BaseDirectory, Path.GetTempPath() })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            try
            {
                var path = Path.Combine(dir, $"cst-crash-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                File.WriteAllText(path, text.Length > 0 ? text.ToString() : ex.GetType().FullName + ": " + ex.Message);
                return path;
            }
            catch { /* read-only folder: try the next one */ }
        }
        return null;
    }

    /// <summary>Memory of the process and of the machine, for a crash report.</summary>
    public static string Memory()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            var s = $"Memory: working set {Mb(p.WorkingSet64)}, peak {Mb(p.PeakWorkingSet64)}, managed heap {Mb(GC.GetTotalMemory(false))}";
#if !NETFRAMEWORK
            var gc = GC.GetGCMemoryInfo();
            s += $", available to the process {Mb(gc.TotalAvailableMemoryBytes)}, machine load {Mb(gc.MemoryLoadBytes)}";
#endif
            return s;
        }
        catch { return "Memory: ?"; }
    }

    private static string Mb(long bytes) => $"{bytes / 1024 / 1024} MB";

    public static bool IsOutOfMemory(Exception ex) =>
        ex is OutOfMemoryException || ex.InnerException is { } inner && IsOutOfMemory(inner)
        || ex is AggregateException a && a.InnerExceptions.Any(IsOutOfMemory);

    /// <summary>Prints the error and the path of its file to the console. Never throws.</summary>
    public static void Tell(Exception ex, string? path)
    {
        try
        {
            try { Console.CursorVisible = true; } catch { }
            Console.ResetColor();
            Console.Error.WriteLine();
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"cst stopped: {ex.GetType().Name}: {ex.Message}");
            Console.ResetColor();
            if (IsOutOfMemory(ex)) Console.Error.WriteLine(Ui.UiApp.OutOfMemoryHint);
            Console.Error.WriteLine(path != null ? $"Details: {path}" : ex.ToString());
        }
        catch { /* nothing more can be done */ }
    }
}
