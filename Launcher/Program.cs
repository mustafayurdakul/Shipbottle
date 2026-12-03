using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

string app = Path.Combine(AppContext.BaseDirectory, "data", "Shipbottle.exe");
if (!File.Exists(app))
{
    MessageBoxW(0, $"Shipbottle's files are missing:\n{app}\n\nExtract the whole zip first, and keep the data folder next to Shipbottle.exe.",
                "Shipbottle", 0x10 /* MB_ICONERROR */);
    return 1;
}

try
{
    // Through the shell, so Windows shows the administrator prompt the app asks for.
    Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(app) })?.Dispose();
}
catch (Win32Exception e) when (e.NativeErrorCode == 1223) // ERROR_CANCELLED: the prompt was declined
{
}
return 0;

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
