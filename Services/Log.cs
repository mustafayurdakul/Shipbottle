using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Shipbottle.Services;

// Session log in the "logs" folder next to the app, so it travels with the portable folder and can be
// sent along with a bug report. Passwords and password hashes are never written.
public static partial class Log
{
    private static readonly Lock Gate = new();
    private static StreamWriter? _writer;
    private static readonly DateTime StartedAt = DateTime.Now;
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    // Start time plus elapsed time: never jumps when Windows changes its clock or time zone
    // (one install log showed 3 hours that were really a time zone switch).
    public static DateTime Now => StartedAt + Clock.Elapsed;

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "logs");
    public static string? FilePath { get; private set; }

    public static string Version =>
        typeof(Log).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    // The rest of the line, quoted or not.
    [GeneratedRegex(@"(password:[ \t]*).+")]
    private static partial Regex PasswordLine();

    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            FilePath = Path.Combine(Folder, $"shipbottle-{StartedAt:yyyyMMdd-HHmmss}.log");
            _writer = new StreamWriter(FilePath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            // A read-only app folder: run without a log file rather than not at all.
            _writer = null;
            FilePath = null;
        }
        Info($"Shipbottle {Version}");
        Info($"Windows: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}, {Environment.ProcessorCount} CPUs");
        Info($"App folder: {AppContext.BaseDirectory}");
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}: {ex}");

    // Output of the installer VM's serial console.
    public static void Vm(string line) => Write("VM", line);

    // Multi-line text such as the autoinstall file, with the password hash removed.
    public static void Block(string title, string text)
    {
        Write("INFO", $"{title}:\n    " + Redact(text).Replace("\n", "\n    "));
    }

    internal static string Redact(string text) => PasswordLine().Replace(text, "$1\"<redacted>\"");

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try { _writer?.WriteLine($"{Now:HH:mm:ss.fff} {level,-5} {message}"); }
            catch { /* Logging must never break the app. */ }
        }
    }
}
