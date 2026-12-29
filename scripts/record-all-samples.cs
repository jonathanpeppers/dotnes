// Usage: dotnet run scripts/record-all-samples.cs
// Builds all samples and runs each ROM in a private Mesen instance
// into samples/{name}/{name}.png or .gif
// Requires: .NET 11+, Windows
#:package System.Drawing.Common@9.*
#:package AnimatedGif@1.*
#:property NoWarn=CA1416

using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AnimatedGif;
using Microsoft.Win32;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("ERROR: This script requires Windows (uses Win32 APIs for window capture).");
    return 1;
}

string repoRoot = Path.GetFullPath(".");

// Static samples get a PNG, animated samples get a GIF
HashSet<string> staticSamples = [
    "hello", "hellofs", "attributetable", "customtile", "tileset1",
    "rletitle", "tint", "staticsprite", "nestedloop"
];

string samplesDir = Path.Combine(repoRoot, "samples");
var sampleDirs = Directory.GetDirectories(samplesDir)
    .Where(d => Directory.GetFiles(d, "*.csproj").Length > 0 || Directory.GetFiles(d, "*.fsproj").Length > 0)
    .OrderBy(d => Path.GetFileName(d))
    .ToList();

Console.WriteLine($"Found {sampleDirs.Count} samples to process");
Console.WriteLine();

int succeeded = 0, failed = 0;

foreach (var sampleDir in sampleDirs)
{
    string name = Path.GetFileName(sampleDir);
    bool isGif = !staticSamples.Contains(name);
    string ext = isGif ? "gif" : "png";
    string outputPath = Path.Combine(sampleDir, $"{name}.{ext}");

    Console.WriteLine($"=== {name} ({ext}) ===");

    try
    {
        var (mesenPath, romPath) = BuildSample(sampleDir);
        int captured = RecordSample(mesenPath, romPath, outputPath, isGif);
        Console.WriteLine(isGif ? $"OK ({captured} frames)" : "OK");
        succeeded++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAILED ({ex.Message})");
        failed++;
    }
}

Console.WriteLine();
Console.WriteLine($"Done: {succeeded} succeeded, {failed} failed");
return failed == 0 ? 0 : 1;

// --- Helper functions ---

(string MesenPath, string RomPath) BuildSample(string sampleDir)
{
    string project = Directory.GetFiles(sampleDir, "*.csproj")
        .Concat(Directory.GetFiles(sampleDir, "*.fsproj")).Single();
    Console.WriteLine("  Building...");
    using var build = Process.Start(new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = sampleDir,
        UseShellExecute = false,
        ArgumentList = { "build", project }
    }) ?? throw new InvalidOperationException("couldn't start the sample build");
    build.WaitForExit();
    if (build.ExitCode != 0)
        throw new InvalidOperationException($"sample build exited with code {build.ExitCode}");

    using var query = Process.Start(new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = sampleDir,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        ArgumentList = { "msbuild", project, "-getProperty:RunCommand,NESTargetPath" }
    }) ?? throw new InvalidOperationException("couldn't start the MSBuild property query");
    string response = query.StandardOutput.ReadToEnd();
    query.WaitForExit();
    if (query.ExitCode != 0)
        throw new InvalidOperationException($"MSBuild property query failed: {response.Trim()}");

    using var result = JsonDocument.Parse(response);
    var properties = result.RootElement.GetProperty("Properties");
    return (GetBuiltPath("RunCommand"), GetBuiltPath("NESTargetPath"));

    string GetBuiltPath(string property)
    {
        string? value = properties.GetProperty(property).GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"MSBuild did not set {property}");
        string path = Path.GetFullPath(value, sampleDir);
        if (!File.Exists(path))
            throw new FileNotFoundException($"{property} points to a missing file: {path}");
        return path;
    }
}

int RecordSample(string mesenPath, string romPath, string outputPath, bool isGif)
{
    var portableDir = Directory.CreateTempSubdirectory("dotnes-record-");
    Process? emulator = null;
    try
    {
        // A portable config beside the copy prevents Mesen from forwarding the ROM to an existing instance.
        string executable = Path.Combine(portableDir.FullName, Path.GetFileName(mesenPath));
        File.Copy(mesenPath, executable);
        File.WriteAllText(Path.Combine(portableDir.FullName, "settings.json"),
            """{"Preferences":{"SingleInstance":false,"AutomaticallyCheckForUpdates":false}}""");

        Console.Write("  Launching... ");
        EnsureNoMesenFileAssociations();
        emulator = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = portableDir.FullName,
            UseShellExecute = false,
            ArgumentList = { "--doNotSaveSettings", romPath }
        }) ?? throw new InvalidOperationException("couldn't start Mesen");

        IntPtr window = WaitForWindow(emulator, Path.GetFileNameWithoutExtension(romPath));
        Console.Write($"Recording {(isGif ? "gif" : "png")}... ");

        if (!isGif)
        {
            using var bmp = CaptureWindow(emulator, window)
                ?? throw new InvalidOperationException("capture returned null");
            bmp.Save(outputPath, ImageFormat.Png);
            return 1;
        }

        int frames = 30;
        int interval = 100;
        int captured = 0;
        using var gif = AnimatedGif.AnimatedGif.Create(outputPath, interval);
        for (int i = 0; i < frames && !emulator.HasExited; i++)
        {
            using var bmp = CaptureWindow(emulator, window);
            if (bmp != null)
            {
                gif.AddFrame(bmp, delay: interval, quality: GifQuality.Bit8);
                captured++;
            }
            if (i < frames - 1) Thread.Sleep(interval);
        }
        if (captured == 0)
            throw new InvalidOperationException("no GIF frames captured");
        return captured;
    }
    finally
    {
        using (emulator)
        {
            if (emulator is { HasExited: false })
            {
                try { emulator.Kill(); }
                catch (InvalidOperationException) when (emulator.HasExited) { }
                if (!emulator.WaitForExit(3000))
                    throw new InvalidOperationException($"Mesen did not exit; temporary files left at {portableDir.FullName}");
            }
        }
        portableDir.Delete(recursive: true);
    }
}

void EnsureNoMesenFileAssociations()
{
    // MesenCE 2.2.1 removes existing Mesen associations at startup with portable defaults.
    using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes");
    if (classes == null)
        return;

    foreach (string name in classes.GetSubKeyNames())
    {
        if (!name.StartsWith('.'))
            continue;
        using var extension = classes.OpenSubKey(name);
        if (extension?.GetValue(null) is "Mesen")
            throw new InvalidOperationException($"Mesen has a Windows file association for {name}; recording would clear it");
    }
}

Bitmap? CaptureWindow(Process emulator, IntPtr window)
{
    NativeMethods.GetWindowThreadProcessId(window, out uint owner);
    if (owner != emulator.Id || emulator.HasExited || !NativeMethods.GetWindowRect(window, out var rect))
        return null;

    int w = rect.Right - rect.Left;
    int h = rect.Bottom - rect.Top;
    if (w <= 0 || h <= 0) return null;

    var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    IntPtr hdc = g.GetHdc();
    bool ok = NativeMethods.PrintWindow(window, hdc, 2);
    g.ReleaseHdc(hdc);
    if (!ok) { bmp.Dispose(); return null; }
    return bmp;
}

IntPtr WaitForWindow(Process emulator, string romName)
{
    string expectedTitle = $"MesenCE - {romName}";
    var title = new StringBuilder(expectedTitle.Length + 2);
    var wait = Stopwatch.StartNew();
    while (wait.Elapsed < TimeSpan.FromSeconds(10))
    {
        if (emulator.HasExited)
            throw new InvalidOperationException($"Mesen exited before opening a window (exit code {emulator.ExitCode})");

        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumWindows((h, _) =>
        {
            if (NativeMethods.IsWindowVisible(h))
            {
                NativeMethods.GetWindowThreadProcessId(h, out uint owner);
                if (owner == emulator.Id &&
                    NativeMethods.GetWindowText(h, title, title.Capacity) == expectedTitle.Length &&
                    title.ToString() == expectedTitle)
                    found = h;
            }
            return found == IntPtr.Zero;
        }, IntPtr.Zero);
        if (found != IntPtr.Zero)
        {
            Thread.Sleep(1000); // Let Mesen render the ROM before the first capture.
            return found;
        }
        Thread.Sleep(250);
    }
    throw new InvalidOperationException($"couldn't find the {romName} window owned by the launched Mesen process");
}

static class NativeMethods
{
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
}
