using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Shipbottle.Services;
using Windows.Graphics;

namespace Shipbottle;

public sealed partial class MainWindow : Window
{
    private const double DefaultLinuxGb = 350;
    private const int DefaultEfiMb = 300;

    // Events fire early while XAML loads; nothing is computed until the window is ready.
    private bool _ready;
    private string _generatedYaml = "";
    private CancellationTokenSource? _install;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _startedAt;

    public MainWindow()
    {
        InitializeComponent();

        SetUpWindow(760, 880);

        SizeSlider.Value = DefaultLinuxGb;
        _ready = true;
        UpdateArea();

        _clock.Tick += (_, _) => ElapsedText.Text = (DateTime.Now - _startedAt).ToString(@"h\:mm\:ss");
        Closed += (_, _) =>
        {
            _install?.Cancel();
            Installer.EmergencyStop();
        };

        _ = LoadDisksAsync();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // Fixed-size window with the app icon, centered on the screen it opens on.
    private void SetUpWindow(int width, int height)
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        string assets = Path.Combine(AppContext.BaseDirectory, "Assets");
        AppWindow.SetIcon(Path.Combine(assets, "Shipbottle.ico"));
        TitleBarIcon.Source = new BitmapImage(new Uri(Path.Combine(assets, "Shipbottle.png")));

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }

        // Scale for the display, but never larger than its work area: the window can't be resized,
        // and the form scrolls if it doesn't fit.
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(width * scale), work.Width);
        int h = Math.Min((int)(height * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
    }

    // ---------- 1. ISO ----------

    private async void BrowseIso_Click(object sender, RoutedEventArgs e)
    {
        // Microsoft.Windows.Storage.Pickers also works when the app runs as administrator.
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".iso");
        var result = await picker.PickSingleFileAsync();
        if (result is null) return;
        IsoBox.Text = result.Path;
    }

    // ---------- 2. Disk ----------

    // The ComboBox shows plain strings; the selected index maps to this list.
    private IReadOnlyList<DiskInfo> _disks = [];

    private DiskInfo? SelectedDisk =>
        DiskCombo.SelectedIndex is var i && i >= 0 && i < _disks.Count ? _disks[i] : null;

    private async Task LoadDisksAsync()
    {
        _disks = [];
        DiskCombo.ItemsSource = null;
        DiskCombo.PlaceholderText = "Searching for disks…";
        try
        {
            var disks = await Task.Run(DiskService.GetEligible);
            _disks = disks;
            DiskCombo.ItemsSource = disks.Select(d => d.ToString()).ToList();
            DiskCombo.PlaceholderText = disks.Count == 0
                ? "No USB disk found. Connect one and refresh."
                : "Select a USB disk";
        }
        catch (Exception ex)
        {
            DiskCombo.PlaceholderText = "Couldn't read disks";
            ShowStatus(InfoBarSeverity.Error, "Couldn't read disks", ex.Message);
        }
        UpdateArea();
    }

    private async void RefreshDisks_Click(object sender, RoutedEventArgs e) => await LoadDisksAsync();

    private void DiskCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateArea();

    // ---------- 3. Space ----------

    private int EfiMb => double.IsNaN(EfiBox.Value) ? DefaultEfiMb : (int)Math.Clamp(EfiBox.Value, 260, 2048);

    private int LinuxGb => (int)Math.Round(SizeSlider.Value);

    private void SizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => UpdateArea();

    private void EfiBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateArea();

    private void UpdateArea()
    {
        if (!_ready) return;

        // shortcut: remaining space is computed from the disk's total size; existing partitions
        // will be read once the install step is added.
        double totalGb = SelectedDisk is { } disk ? Math.Floor(disk.SizeGb) : 1000;
        SizeSlider.Maximum = Math.Max(SizeSlider.Minimum, totalGb - 1);

        double linux = LinuxGb;
        double rest = Math.Max(0, totalGb - linux);
        DataCol.Width = new GridLength(Math.Max(rest, 0.001), GridUnitType.Star);
        LinuxCol.Width = new GridLength(Math.Max(linux, 0.001), GridUnitType.Star);

        SizeText.Text = $"{linux:0} GB";
        AreaSummary.Text = $"EFI {EfiMb} MB · Ubuntu {linux:0} GB · {rest:0} GB stays as data space.";
        RegenerateYaml();
    }

    // ---------- 4. User ----------

    private string UserName => UserBox.Text.Trim();

    private void UserBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        UserError.Visibility = Autoinstall.IsValidUser(UserName) ? Visibility.Collapsed : Visibility.Visible;
        RegenerateYaml();
    }

    // ---------- Advanced: autoinstall file ----------

    // Once the user edits the file by hand, form changes no longer overwrite it.
    private bool YamlEditedByUser => Autoinstall.Normalize(YamlBox.Text) != _generatedYaml;

    private void RegenerateYaml()
    {
        if (!_ready || YamlEditedByUser) return;
        _generatedYaml = Autoinstall.Template(UserName);
        YamlBox.Text = _generatedYaml;
    }

    private void ResetYaml_Click(object sender, RoutedEventArgs e)
    {
        YamlBox.Text = _generatedYaml = "";
        RegenerateYaml();
    }

    // ---------- Footer: install ----------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_install is not null)
        {
            _install.Cancel();
            InstallButton.IsEnabled = false;
            ProgressText.Text = "Stopping…";
            return;
        }

        if (ValidateForm() is { } problem)
        {
            ShowStatus(InfoBarSeverity.Warning, "Can't install yet", problem);
            return;
        }

        var request = new InstallRequest(
            IsoPath: IsoBox.Text,
            Disk: SelectedDisk!,
            UserDataTemplate: Autoinstall.Normalize(YamlBox.Text),
            Password: PassBox.Password,
            EspBytes: (ulong)EfiMb * DiskLayout.MiB,
            RootBytes: (ulong)LinuxGb * 1_000_000_000UL);

        Status.IsOpen = false;
        SetBusy(true, "Checking the disk, QEMU and the ISO…");
        PreparedInstall prepared;
        try
        {
            prepared = await Task.Run(() => Installer.Prepare(request));
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowStatus(InfoBarSeverity.Error, "Can't install", ex.Message);
            return;
        }

        if (!await ConfirmAsync(prepared))
        {
            prepared.Dispose();
            SetBusy(false);
            ShowStatus(InfoBarSeverity.Informational, "Install cancelled", "Nothing was changed.");
            return;
        }

        _install = new CancellationTokenSource();
        InstallButton.Content = "Cancel";
        InstallButton.IsEnabled = true;
        try
        {
            await Installer.ExecuteAsync(prepared, new Progress<string>(line => ProgressText.Text = line), _install.Token);
            ShowStatus(InfoBarSeverity.Success, "Ubuntu is installed",
                "Restart, open your PC's boot menu and choose the USB disk to start Ubuntu. Windows starts as before when you don't.");
        }
        catch (OperationCanceledException)
        {
            ShowStatus(InfoBarSeverity.Warning, "Install cancelled",
                "The installer was stopped. Run Install again to replace the partitions it created.");
        }
        catch (Exception ex)
        {
            ShowStatus(InfoBarSeverity.Error, "Install failed",
                $"{ex.Message}\nRun Install again to replace the partitions it created.");
        }
        finally
        {
            prepared.Dispose();
            _install.Dispose();
            _install = null;
            SetBusy(false);
        }
    }

    private string? ValidateForm()
    {
        if (!File.Exists(IsoBox.Text)) return "Select an Ubuntu Desktop ISO file.";
        if (SelectedDisk is null) return "Select the USB disk to install on.";
        if (!Autoinstall.IsValidUser(UserName)) return "Enter a valid username.";
        if (PassBox.Password.Length == 0) return "Enter a password.";
        if (!Autoinstall.HasStorage(Autoinstall.Normalize(YamlBox.Text)))
            return "The autoinstall file must keep its storage section; without it Ubuntu's installer would erase the whole USB disk. Use Reset to default.";
        return null;
    }

    // Shows exactly what will change before anything is written.
    private async Task<bool> ConfirmAsync(PreparedInstall prepared)
    {
        var plan = prepared.Plan;
        static string Gb(ulong bytes) => $"{bytes / 1e9:0.#} GB";

        var steps = new List<string>();
        if (plan.InitializeGpt) steps.Add("• Create a new GPT partition table (the disk has no partitions).");
        if (plan.Delete.Count > 0) steps.Add("• Delete the previous Shipbottle install on this disk.");
        if (plan.Shrink is { } s)
        {
            string name = s.Label.Length > 0 ? $"{s.FileSystem}, \"{s.Label}\"" : s.FileSystem;
            steps.Add($"• Shrink partition {s.Number} ({name}) from {Gb(s.Size)} to {Gb(plan.ShrinkToSize)}. Its files are kept.");
        }
        steps.Add($"• Create a {plan.EspSize / DiskLayout.MiB} MB EFI partition and a {Gb(plan.RootSize)} Ubuntu partition.");

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Install Ubuntu on {prepared.Disk.FriendlyName}?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"Shipbottle will make these changes to {prepared.Disk}:\n\n{string.Join("\n", steps)}\n\n" +
                       "Nothing else on this disk or on any other disk is changed. Back up important files on this disk first.",
            },
            PrimaryButtonText = "Install",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void SetBusy(bool busy, string text = "")
    {
        FormScroll.IsEnabled = !busy;
        WarningPanel.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Spinner.IsActive = busy;
        ProgressText.Text = text;
        InstallButton.Content = "Install";
        InstallButton.IsEnabled = !busy;
        if (busy)
        {
            _startedAt = DateTime.Now;
            ElapsedText.Text = "0:00:00";
            _clock.Start();
        }
        else
        {
            _clock.Stop();
        }
    }

    // ---------- Helpers ----------

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        Status.Severity = severity;
        Status.Title = title;
        Status.Message = message;
        Status.IsOpen = true;
    }
}
