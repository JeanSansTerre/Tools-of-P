using System.Windows.Input;
using System.Windows.Threading;
using ToolsOfP.Game;
using ToolsOfP.Settings;
using ToolsOfP.Updates;

namespace ToolsOfP.ViewModels;

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly GameConnection _game = new();
    private readonly DispatcherTimer _timer;
    private bool _attaching, _updating;
    private UpdateInfo? _update;
    private string _status = "Looking for Lies of P...", _statusDetail = "", _lastAction = "", _updateStatus = "";
    private string _hp = "-", _stamina = "-", _ergo = "-", _tokenBox = "";
    private bool _isAttached, _inGame;

    public AppSettings Settings { get; } = AppSettings.Load();

    public MainViewModel()
    {
        CheckUpdatesCommand = new RelayCommand(() => _ = CheckUpdatesAsync(userAsked: true), () => !_updating);
        InstallUpdateCommand = new RelayCommand(() => _ = InstallUpdateAsync(), () => _update is not null && !_updating);
        SaveTokenCommand = new RelayCommand(SaveToken);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        if (Settings.CheckUpdatesAtStartup) _ = CheckUpdatesAsync(userAsked: false);
    }

    public string Version => "v" + Updater.CurrentVersion.ToString(3);

    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public string StatusDetail { get => _statusDetail; private set => Set(ref _statusDetail, value); }
    public bool IsAttached { get => _isAttached; private set => Set(ref _isAttached, value); }
    public bool InGame { get => _inGame; private set => Set(ref _inGame, value); }
    public string LastAction { get => _lastAction; set => Set(ref _lastAction, value); }

    public string HpText { get => _hp; private set => Set(ref _hp, value); }
    public string StaminaText { get => _stamina; private set => Set(ref _stamina, value); }
    public string ErgoText { get => _ergo; private set => Set(ref _ergo, value); }

    public bool AlwaysOnTop
    {
        get => Settings.AlwaysOnTop;
        set { Settings.AlwaysOnTop = value; Settings.Save(); OnPropertyChanged(); }
    }

    // ---------- Game loop ----------

    private void Tick()
    {
        if (!_game.IsAttached)
        {
            IsAttached = false;
            InGame = false;
            HpText = StaminaText = ErgoText = "-";
            if (!_attaching)
            {
                _attaching = true;
                Task.Run(() =>
                {
                    try { _game.TryAttach(_cts.Token); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { _game.Detach(); }
                    finally { _attaching = false; }
                });
            }
            StatusText = _game.Status;
            StatusDetail = _game.Detail;
            return;
        }

        IsAttached = true;
        StatusText = _game.Status;
        StatusDetail = _game.Detail;

        var p = _game.ReadPlayer();
        InGame = p is not null;
        if (p is null)
        {
            HpText = StaminaText = ErgoText = "-";
            return;
        }
        HpText = $"{p.Hp} / {p.HpMax}";
        StaminaText = $"{p.Stamina} / {p.StaminaMax}";
        ErgoText = p.Ergo.ToString("N0");
    }

    // ---------- Updates ----------

    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand SaveTokenCommand { get; }

    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    public bool UpdateAvailable => _update is not null;
    public bool NoUpdateAvailable => _update is null;
    public string UpdateButtonText => _update is null ? "" : $"Update to {_update.Version.ToString(3)}";

    public bool TestBuilds
    {
        get => Settings.TestBuilds;
        set
        {
            Settings.TestBuilds = value; Settings.Save(); OnPropertyChanged();
            _update = null; RaiseUpdateProps();
            _ = CheckUpdatesAsync(userAsked: true);
        }
    }

    public bool CheckUpdatesAtStartup
    {
        get => Settings.CheckUpdatesAtStartup;
        set { Settings.CheckUpdatesAtStartup = value; Settings.Save(); OnPropertyChanged(); }
    }

    /// <summary>Only needed while the GitHub repo is private.</summary>
    public string TokenBox { get => _tokenBox; set => Set(ref _tokenBox, value); }
    public bool HasToken => !string.IsNullOrEmpty(Settings.GitHubTokenProtected);

    private void SaveToken()
    {
        Settings.GitHubTokenProtected = Updater.ProtectToken(TokenBox);
        Settings.Save();
        TokenBox = "";
        OnPropertyChanged(nameof(HasToken));
        LastAction = HasToken ? "GitHub token saved (encrypted for your Windows account)." : "GitHub token removed.";
        _ = CheckUpdatesAsync(userAsked: true);
    }

    private void RaiseUpdateProps()
    {
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(NoUpdateAvailable));
        OnPropertyChanged(nameof(UpdateButtonText));
    }

    private async Task CheckUpdatesAsync(bool userAsked)
    {
        var token = Updater.UnprotectToken(Settings.GitHubTokenProtected);
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        if (userAsked) UpdateStatus = "Checking...";
        try
        {
            var info = await Updater.CheckAsync(token, Settings.TestBuilds, _cts.Token);
            var current = Updater.CurrentVersion;
            _update = info.Version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0)) ? info : null;
            UpdateStatus = _update is null
                ? $"You have the latest build ({current.ToString(3)})."
                : $"Build {info.Version.ToString(3)} is available.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _update = null;
            if (userAsked) UpdateStatus = "Update check failed: " + ex.Message;
        }
        finally
        {
            _updating = false;
            RaiseUpdateProps();
            if (userAsked) LastAction = UpdateStatus;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task InstallUpdateAsync()
    {
        var token = Updater.UnprotectToken(Settings.GitHubTokenProtected);
        if (_update is null) return;
        _updating = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            Settings.Save();
            var progress = new Progress<double>(f => LastAction = $"Downloading build {_update.Version.ToString(3)}... {f:P0}");
            await Updater.DownloadAndRestartAsync(token, _update, Settings.TestBuilds, progress, _cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastAction = "Update failed: " + ex.Message;
            _updating = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _cts.Cancel();
        _game.Dispose();
        Settings.Save();
    }
}
