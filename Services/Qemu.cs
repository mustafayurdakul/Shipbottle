namespace UsbUbuntuInstaller.Services;

public static class Qemu
{
    // QEMU runs from the "qemu" folder next to the app; it is never installed into Windows.
    public static string Folder => Path.Combine(AppContext.BaseDirectory, "qemu");
    public static string Exe => Path.Combine(Folder, "qemu-system-x86_64.exe");

    private static string FirmwareCode => Path.Combine(Folder, "share", "edk2-x86_64-code.fd");
    private static string FirmwareVars => Path.Combine(Folder, "share", "edk2-i386-vars.fd");

    public static string? FindProblem()
    {
        foreach (var path in new[] { Exe, FirmwareCode, FirmwareVars })
        {
            if (!File.Exists(path)) return $"Not found: {path}";
        }
        return null;
    }
}
