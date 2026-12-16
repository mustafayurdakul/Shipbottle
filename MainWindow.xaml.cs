using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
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
    private bool _drawing;
    private string _generatedYaml = "";
    private CancellationTokenSource? _install;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _startedAt;

    public MainWindow()
    {
        InitializeComponent();

        SetUpWindow(600, 860);
        BuildSteps();

        SizeSlider.Value = DefaultLinuxGb;
        _ready = true;
        UpdateArea();

        _clock.Tick += (_, _) => UpdateClock();
        Closed += (_, _) =>
        {
            Log.Info("Window closed");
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
        Log.Info($"Window {w}x{h} px at scale {scale:0.##}");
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
        Log.Info($"ISO selected: {result.Path}");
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
            ShowInternalDisks(await Task.Run(DiskService.GetInternal));
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't read disks", ex);
            DiskCombo.PlaceholderText = "Couldn't read disks";
            InternalHint.Text = "Couldn't read disks";
            ShowStatus(InfoBarSeverity.Error, "Couldn't read disks", ex.Message, withLog: true);
        }
        UpdateArea();
    }

    private async void RefreshDisks_Click(object sender, RoutedEventArgs e) => await LoadDisksAsync();

    // Partitions of the selected disk and how small its last NTFS partition can get, read once on
    // selection so the bar can follow the slider. Null while unknown.
    private (IReadOnlyList<PartitionInfo> Partitions, ulong ShrinkMin)? _layout;
    private int _layoutRequest;
    private string? _loggedPlanError;

    private void DiskCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => _ = ReloadLayoutAsync();

    private async Task ReloadLayoutAsync()
    {
        _layout = null;
        UpdateArea();
        if (SelectedDisk is not { } disk) return;

        Log.Info($"Disk selected: {disk.Number}, {disk}");
        int request = ++_layoutRequest;
        try
        {
            var layout = await Task.Run(() => DiskService.ReadLayout(disk));
            if (request != _layoutRequest) return; // another disk was selected meanwhile
            _layout = layout;
            UpdateArea();
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't read the disk's partitions", ex);
            if (request == _layoutRequest)
                ShowStatus(InfoBarSeverity.Error, "Couldn't read the disk's partitions", ex.Message, withLog: true);
        }
    }

    // ---------- 3. Space ----------

    private int EfiMb => double.IsNaN(EfiBox.Value) ? DefaultEfiMb : (int)Math.Clamp(EfiBox.Value, 260, 2048);
    private ulong EspBytes => (ulong)EfiMb * DiskLayout.MiB;

    private int LinuxGb => (int)Math.Round(SizeSlider.Value);
    private ulong RootBytes => (ulong)LinuxGb * 1_000_000_000UL;

    private void SizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => UpdateArea();

    private void EfiBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateArea();

    // Redraws the disk bar, the legend and the plan note for the selected disk and sizes.
    private void UpdateArea()
    {
        if (!_ready || _drawing) return;
        _drawing = true;
        try
        {
            LayoutBar.Children.Clear();
            LayoutBar.ColumnDefinitions.Clear();
            LegendGrid.Children.Clear();
            LegendGrid.RowDefinitions.Clear();
            PlanError.Visibility = Visibility.Collapsed;
            PlanText.Visibility = Visibility.Visible;

            if (SelectedDisk is not { } disk)
            {
                SizeText.Text = $"{LinuxGb} GB";
                PlanText.Text = "Select a disk to see how it will be divided.";
                return;
            }
            if (_layout is not { } layout)
            {
                SizeText.Text = $"{LinuxGb} GB";
                PlanText.Text = "Reading the disk…";
                return;
            }

            // The slider stops at the largest Ubuntu partition that really fits.
            ulong maxRoot = DiskLayout.MaxRootBytes(disk.PartitionStyle, disk.Size, layout.Partitions, EspBytes, layout.ShrinkMin);
            double maxGb = Math.Floor((maxRoot > DiskLayout.MiB ? maxRoot - DiskLayout.MiB : 0) / 1e9);
            SizeSlider.Maximum = Math.Max(SizeSlider.Minimum, maxGb);
            SizeText.Text = $"{LinuxGb} GB";

            var (plan, error) = DiskLayout.Plan(disk.PartitionStyle, disk.Size, layout.Partitions, EspBytes, RootBytes, layout.ShrinkMin);
            if (error != _loggedPlanError && (_loggedPlanError = error) is not null) Log.Warn($"Plan not possible: {error}");
            var segments = DiskLayout.Segments(disk.Size, layout.Partitions, plan);
            DrawBar(segments);
            DrawLegend(segments, disk.Size);

            if (plan is null)
            {
                PlanText.Visibility = Visibility.Collapsed;
                PlanError.Text = error;
                PlanError.Visibility = Visibility.Visible;
                return;
            }

            var notes = new List<string>();
            if (plan.InitializeGpt) notes.Add("The disk is empty and gets a new GPT partition table.");
            if (plan.Delete.Count > 0) notes.Add("The previous Shipbottle install on this disk is replaced.");
            notes.Add(plan.Shrink is { } s
                ? $"Partition {s.Number} ({PartitionName(s)}) shrinks from {DiskLayout.Gb(s.Size)} to {DiskLayout.Gb(plan.ShrinkToSize)}; its files are kept."
                : "Ubuntu goes into free space; nothing else on the disk changes.");
            PlanText.Text = string.Join(" ", notes);
        }
        finally
        {
            _drawing = false;
            RegenerateYaml();
        }
    }

    private Style SegmentStyle(SegmentKind kind) => (Style)RootGrid.Resources[$"Segment{kind}"];

    private void DrawBar(IReadOnlyList<Segment> segments)
    {
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            // Tiny parts (the EFI partition) keep a visible sliver.
            LayoutBar.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(s.Size, 1), GridUnitType.Star),
                MinWidth = s.Kind == SegmentKind.Efi ? 6 : s.Kind == SegmentKind.Free ? 0 : 3,
            });
            var block = new Border { Style = SegmentStyle(s.Kind) };
            ToolTipService.SetToolTip(block, $"{s.Label} · {DiskLayout.Gb(s.Size)}");
            Grid.SetColumn(block, i);
            LayoutBar.Children.Add(block);
        }
    }

    private void DrawLegend(IReadOnlyList<Segment> segments, ulong diskSize)
    {
        var caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        var hint = (Style)RootGrid.Resources["Hint"];
        (SegmentKind Kind, string Name)[] order =
        [
            (SegmentKind.Ubuntu, "Ubuntu"),
            (SegmentKind.Efi, "EFI"),
            (SegmentKind.Storage, "Storage"),
            (SegmentKind.Free, "Free"),
            (SegmentKind.Other, "Reserved and other"),
        ];

        int row = 0;
        foreach (var (kind, name) in order)
        {
            var parts = segments.Where(s => s.Kind == kind).ToList();
            if (parts.Count == 0) continue;
            ulong size = parts.Aggregate(0UL, (sum, s) => sum + s.Size);
            string label = kind == SegmentKind.Storage ? $"{name} · {string.Join(", ", parts.Select(p => p.Label))}" : name;

            LegendGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            AddCell(new Border { Style = SegmentStyle(kind), Width = 10, Height = 10, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center }, row, 0);
            AddCell(new TextBlock { Text = label, Style = caption, TextTrimming = TextTrimming.CharacterEllipsis }, row, 1);
            AddCell(new TextBlock { Text = DiskLayout.Gb(size), Style = caption, HorizontalAlignment = HorizontalAlignment.Right }, row, 2);
            AddCell(new TextBlock { Text = Percent(size, diskSize), Style = hint, HorizontalAlignment = HorizontalAlignment.Right }, row, 3);
            row++;
        }
    }

    private void AddCell(FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        LegendGrid.Children.Add(element);
    }

    private static string Percent(ulong part, ulong whole)
    {
        double p = whole == 0 ? 0 : part * 100.0 / whole;
        return p < 0.1 ? "<0.1%" : p < 10 ? $"{p:0.#}%" : $"{p:0}%";
    }

    private static string PartitionName(PartitionInfo p) =>
        p.Label.Length > 0 ? $"{p.FileSystem}, \"{p.Label}\"" : p.FileSystem;

    // ---------- 4. Internal disks ----------

    // Checked (the default) hides the disk in Ubuntu. Each box's Tag is the disk's Autoinstall.DiskId.
    // A refresh keeps the boxes the user unchecked.
    private void ShowInternalDisks(IReadOnlyList<DiskInfo> disks)
    {
        var shown = ShownDisks;
        InternalPanel.Children.Clear();
        foreach (var d in disks)
        {
            string id = Autoinstall.DiskId(d.SerialNumber);
            Log.Info($"Internal disk {d.Number}: {d.FriendlyName}, {DiskLayout.Gb(d.Size)}, id {(id.Length > 0 ? id : "none")}");
            // The reason goes in the label: WinUI shows no tooltip on a disabled control.
            InternalPanel.Children.Add(new CheckBox
            {
                Content = $"{d.FriendlyName} · {d.SizeGb:0} GB" + (id.Length > 0 ? "" : " (no serial number, stays hidden)"),
                IsChecked = !shown.Contains(id),
                Tag = id,
                IsEnabled = id.Length > 0,
            });
        }
        InternalHint.Text = disks.Count == 0
            ? "No internal NVMe or SATA disk found."
            : "Checked disks are hidden in Ubuntu. Disks of other PCs are always hidden.";
    }

    private List<string> ShownDisks =>
        InternalPanel.Children.OfType<CheckBox>().Where(b => b.IsChecked != true).Select(b => (string)b.Tag).ToList();

    // ---------- 5. User ----------

    private string UserName => UserBox.Text.Trim();

    private void UserBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        UserError.Visibility = Autoinstall.IsValidUser(UserName) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- Advanced ----------

    // Once the user edits the file by hand, form changes no longer overwrite it.
    private bool YamlEditedByUser => Autoinstall.Normalize(YamlBox.Text) != _generatedYaml;

    private void RegenerateYaml()
    {
        if (!_ready || YamlEditedByUser) return;
        _generatedYaml = Autoinstall.Template();
        YamlBox.Text = _generatedYaml;
    }

    private void ResetYaml_Click(object sender, RoutedEventArgs e)
    {
        YamlBox.Text = _generatedYaml = "";
        RegenerateYaml();
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => ShowLog();

    private static void ShowLog()
    {
        try
        {
            if (Log.FilePath is { } path) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(Log.Folder)) Process.Start("explorer.exe", $"\"{Log.Folder}\"");
        }
        catch (Exception ex)
        {
            Log.Error("Couldn't open the logs folder", ex);
        }
    }

    // ---------- Install ----------

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_install is not null)
        {
            Log.Info("Cancel clicked");
            _install.Cancel();
            InstallButton.IsEnabled = false;
            StageText.Text = "Stopping…";
            return;
        }

        if (ValidateForm() is { } problem)
        {
            Log.Info($"Install not started: {problem}");
            ShowStatus(InfoBarSeverity.Warning, "Can't install yet", problem);
            return;
        }

        var request = new InstallRequest(
            IsoPath: IsoBox.Text,
            Disk: SelectedDisk!,
            UserDataTemplate: Autoinstall.Normalize(YamlBox.Text),
            User: UserName,
            Password: PassBox.Password,
            EspBytes: EspBytes,
            RootBytes: RootBytes,
            DownloadUpdates: UpdatesToggle.IsOn,
            ShownDisks: ShownDisks);

        Status.IsOpen = false;
        StartProgress();
        PreparedInstall prepared;
        try
        {
            prepared = await Task.Run(() => Installer.Prepare(request));
        }
        catch (Exception ex)
        {
            Log.Error($"Checks failed: {ex.Message}", ex is InstallException ? null : ex);
            EndProgress("Install didn't start", failed: true);
            ShowStatus(InfoBarSeverity.Error, "Can't install", ex.Message, withLog: true);
            return;
        }

        if (!await ConfirmAsync(prepared))
        {
            Log.Info("Confirmation declined");
            prepared.Dispose();
            EndProgress("", failed: false, keepCard: false);
            ShowStatus(InfoBarSeverity.Informational, "Install cancelled", "Nothing was changed.");
            return;
        }
        Log.Info("Confirmation accepted");

        _install = new CancellationTokenSource();
        InstallButton.Content = "Cancel";
        InstallButton.IsEnabled = true;
        try
        {
            await Installer.ExecuteAsync(prepared, new Progress<InstallStage>(SetStage), _install.Token);
            EndProgress("Ubuntu is installed", failed: false);
            ShowStatus(InfoBarSeverity.Success, "Ubuntu is installed",
                "Restart, open your PC's boot menu and choose the USB disk to start Ubuntu. Windows starts as before when you don't.");
        }
        catch (OperationCanceledException)
        {
            EndProgress("Install cancelled", failed: true);
            ShowStatus(InfoBarSeverity.Warning, "Install cancelled",
                "The installer was stopped. Run Install again to replace the partitions it created.", withLog: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Install failed: {ex.Message}", ex is InstallException ? null : ex);
            EndProgress("Install didn't finish", failed: true);
            ShowStatus(InfoBarSeverity.Error, "Install failed",
                $"{ex.Message}\nRun Install again to replace the partitions it created. The log has the details.", withLog: true);
        }
        finally
        {
            prepared.Dispose();
            _install.Dispose();
            _install = null;
            _ = ReloadLayoutAsync(); // the disk's layout has changed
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
        if (ShownDisks.Count > 0 && !Autoinstall.Normalize(YamlBox.Text).Contains(Autoinstall.ShowDisksToken))
            return $"The autoinstall file must keep {Autoinstall.ShowDisksToken} to show the unchecked internal disks in Ubuntu. Use Reset to default.";
        return null;
    }

    // Shows exactly what will change before anything is written.
    private async Task<bool> ConfirmAsync(PreparedInstall prepared)
    {
        var plan = prepared.Plan;

        var steps = new List<string>();
        if (plan.InitializeGpt) steps.Add("• Create a new GPT partition table (the disk has no partitions).");
        if (plan.Delete.Count > 0) steps.Add("• Delete the previous Shipbottle install on this disk.");
        if (plan.Shrink is { } s)
            steps.Add($"• Shrink partition {s.Number} ({PartitionName(s)}) from {DiskLayout.Gb(s.Size)} to {DiskLayout.Gb(plan.ShrinkToSize)}. Its files are kept.");
        steps.Add($"• Create a {plan.EspSize / DiskLayout.MiB} MB EFI partition and a {DiskLayout.Gb(plan.RootSize)} Ubuntu partition.");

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

    // ---------- Progress ----------

    private static readonly string[] StepNames =
    [
        "Check the disk, QEMU and the ISO",
        "Prepare the disk",
        "Start Ubuntu's installer",
        "Install Ubuntu",
        "Apply Shipbottle's settings",
        "Finish and return the disk to Windows",
    ];

    private static readonly string[] StepShortNames =
        ["Checking", "Preparing the disk", "Starting the installer", "Installing Ubuntu", "Applying settings", "Finishing"];

    private enum StepState { Pending, Active, Done, Failed }

    private sealed class StepRow(FontIcon icon, ProgressRing ring, TextBlock name, TextBlock time)
    {
        public FontIcon Icon { get; } = icon;
        public ProgressRing Ring { get; } = ring;
        public TextBlock Name { get; } = name;
        public TextBlock Time { get; } = time;
        public DateTime? Started { get; set; }
        public StepState State { get; set; }
    }

    private readonly List<StepRow> _steps = [];
    private int _currentStep = -1;

    private void BuildSteps()
    {
        var hint = (Style)RootGrid.Resources["Hint"];
        foreach (string text in StepNames)
        {
            var icon = new FontIcon { FontSize = 14, Style = (Style)RootGrid.Resources["StepPending"] };
            var ring = new ProgressRing { Width = 16, Height = 16, IsActive = false, Visibility = Visibility.Collapsed };
            var name = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            var time = new TextBlock { Style = hint, VerticalAlignment = VerticalAlignment.Center };

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(icon);
            row.Children.Add(ring);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(time, 2);
            row.Children.Add(name);
            row.Children.Add(time);
            StepsPanel.Children.Add(row);
            _steps.Add(new StepRow(icon, ring, name, time));
        }
    }

    private void MarkStep(int index, StepState state)
    {
        var step = _steps[index];
        if (state == StepState.Active) step.Started = Log.Now;
        if (state is StepState.Done or StepState.Failed && step.Started is { } started)
            step.Time.Text = (Log.Now - started).ToString(@"m\:ss");
        if (state == StepState.Pending) { step.Started = null; step.Time.Text = ""; }

        step.State = state;
        step.Ring.IsActive = state == StepState.Active;
        step.Ring.Visibility = state == StepState.Active ? Visibility.Visible : Visibility.Collapsed;
        step.Icon.Visibility = state == StepState.Active ? Visibility.Collapsed : Visibility.Visible;
        string style = state switch { StepState.Done => "StepDone", StepState.Failed => "StepFailed", _ => "StepPending" };
        step.Icon.Style = (Style)RootGrid.Resources[style];
        step.Name.FontWeight = state == StepState.Active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SetStage(InstallStage stage)
    {
        int index = (int)stage;
        if (index <= _currentStep) return;
        for (int i = 0; i < index; i++)
            if (_steps[i].State is StepState.Pending or StepState.Active) MarkStep(i, StepState.Done);
        MarkStep(index, StepState.Active);
        _currentStep = index;
        StageText.Text = $"{StepShortNames[index]} · step {index + 1} of {StepNames.Length}";
        StageBar.Value = index;
    }

    private void StartProgress()
    {
        for (int i = 0; i < _steps.Count; i++) MarkStep(i, StepState.Pending);
        _currentStep = -1;
        ProgressTitle.Text = "Installing Ubuntu";
        ProgressCard.Visibility = Visibility.Visible;
        FormPanel.Visibility = Visibility.Collapsed;
        WarningPanel.Visibility = Visibility.Collapsed;
        BusyPanel.Visibility = Visibility.Visible;
        StageBar.Maximum = StepNames.Length;
        StageBar.Value = 0;
        StageBar.Visibility = Visibility.Visible;
        InstallButton.Content = "Install";
        InstallButton.IsEnabled = false;
        FormScroll.ChangeView(null, 0, null);

        _startedAt = Log.Now;
        UpdateClock();
        _clock.Start();
        SetStage(InstallStage.Checking);
    }

    private void EndProgress(string title, bool failed, bool keepCard = true)
    {
        _clock.Stop();
        if (failed && _currentStep >= 0) MarkStep(_currentStep, StepState.Failed);
        if (!failed && keepCard)
        {
            for (int i = 0; i < _steps.Count; i++)
                if (_steps[i].State != StepState.Done) MarkStep(i, StepState.Done);
        }
        Log.Info($"Install ended: {(title.Length > 0 ? title : "cancelled before any change")} after {Log.Now - _startedAt:h\\:mm\\:ss}");

        ProgressTitle.Text = title;
        ProgressCard.Visibility = keepCard ? Visibility.Visible : Visibility.Collapsed;
        FormPanel.Visibility = Visibility.Visible;
        WarningPanel.Visibility = Visibility.Visible;
        BusyPanel.Visibility = Visibility.Collapsed;
        StageBar.Visibility = Visibility.Collapsed;
        InstallButton.Content = "Install";
        InstallButton.IsEnabled = true;
    }

    private void UpdateClock() => ElapsedText.Text = $"{Log.Now - _startedAt:h\\:mm\\:ss} elapsed";

    // ---------- Helpers ----------

    private void ShowStatus(InfoBarSeverity severity, string title, string message, bool withLog = false)
    {
        Status.Severity = severity;
        Status.Title = title;
        Status.Message = message;
        if (withLog && Log.FilePath is not null)
        {
            var button = new Button { Content = "Show log" };
            button.Click += (_, _) => ShowLog();
            Status.ActionButton = button;
        }
        else
        {
            Status.ActionButton = null;
        }
        Status.IsOpen = true;
    }
}
