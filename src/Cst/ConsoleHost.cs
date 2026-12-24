using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cst;

/// <summary>
/// Keeps the console window open after an error. A window opened for cst itself (double click, shortcut) closes with the
/// process, so there the work goes to a child cst in the same window and this process only waits: whatever ends the
/// child (also what no handler can catch: the runtime out of memory, a stack overflow, a killed process), the window
/// stays until a key is pressed.
/// </summary>
public static class ConsoleHost
{
    private const string ChildVariable = "CST_SUPERVISED";
    /// <summary>Exit code of a process ended by Ctrl+C (STATUS_CONTROL_C_EXIT).</summary>
    private const int CtrlC = unchecked((int)0xC000013A);

    /// <summary>True in the child: its parent keeps the window open.</summary>
    public static bool IsChild => Environment.GetEnvironmentVariable(ChildVariable) != null;

    public static void WaitForKey()
    {
        try
        {
            Console.Error.WriteLine("Press any key to close...");
            while (Console.KeyAvailable) Console.ReadKey(true);
            Console.ReadKey(true);
        }
        catch { /* no console */ }
    }

#if !NETFRAMEWORK
    /// <summary>Runs cst; in its own window through a child process, and after an error waits for a key.</summary>
    public static async Task<int> RunAsync(string[] args, Func<string[], Task<int>> run)
    {
        if (!OwnsWindow()) return await run(args);
        int code;
        try { code = RunChild(args) ?? await run(args); }
        catch (Exception ex)
        {
            Crash.Tell(ex, Crash.Report(ex, "start"));
            code = 10;
        }
        if (code is 0 or CtrlC) return code;
        try { Console.CursorVisible = true; Console.ResetColor(); } catch (IOException) { }
        Console.Error.WriteLine();
        Console.Error.WriteLine(code is > 0 and <= 10
            ? $"cst ended with an error (code {code}), see above."
            : $"cst was stopped unexpectedly (code {code}, 0x{code:X8}).");
        WaitForKey();
        return code;
    }

    /// <summary>Exit code of the child; null when it cannot be started ("dotnet cst.dll", a blocked start).</summary>
    private static int? RunChild(string[] args)
    {
        var self = Environment.ProcessPath;
        if (self == null || !Path.GetFileNameWithoutExtension(self).Equals("cst", StringComparison.OrdinalIgnoreCase)) return null;
        var info = new ProcessStartInfo(self) { UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment[ChildVariable] = "1";
        // Ctrl+C is for the child; this process ends after it.
        ConsoleCancelEventHandler ignore = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += ignore;
        try
        {
            using var child = Process.Start(info);
            if (child == null) return null;
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (Win32Exception) { return null; }
        finally { Console.CancelKeyPress -= ignore; }
    }

    /// <summary>True when cst is the only process of the console window, so the window closes with it.</summary>
    private static bool OwnsWindow() =>
        OperatingSystem.IsWindows() && Ui.UiInput.IsInteractive() && GetConsoleProcessList(new uint[2], 2) == 1;

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] processes, uint count);
#endif
}
