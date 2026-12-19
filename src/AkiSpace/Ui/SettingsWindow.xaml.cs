using System.ComponentModel;
using System.Windows;
using System.Windows.Forms;
using AkiSpace.Common;
using AkiSpace.Services;
using WinFormsDialogResult = System.Windows.Forms.DialogResult;

namespace AkiSpace.Ui;

/// <summary>
/// Settings window. Saving writes all AppSettings fields through
/// SettingsService.Update; the password field only overwrites when non-empty,
/// so saving without typing leaves the stored password untouched.
/// </summary>
public partial class SettingsWindow : ChromeWindow
{
    private readonly SettingsService _settingsService;

    public SettingsWindow(SettingsService settingsService)
    {
        InitializeComponent();
        _settingsService = settingsService;
        LoadSettings();
    }

    /// <summary>Live preview: applies the picked color pack immediately without persisting it.</summary>
    private void OnThemePreview(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string theme })
        {
            ThemeManager.Current.SetTheme(theme, persist: false);
        }
    }

    /// <summary>
    /// Standard-RDP selection guard: on a Home edition without the unlock layer,
    /// standard RDP cannot connect — warn immediately (before saving) and point at
    /// the env check, which can install the layer with one click. Cheap registry
    /// probes only (no listener round-trip).
    /// </summary>
    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        // During XAML parse the radio's IsChecked="True" fires this before the
        // warning TextBlock (declared below it) exists — LoadSettings applies the
        // warning explicitly after the controls are ready.
        if (StandardWarn is null) return;
        UpdateStandardWarn();
    }

    private void UpdateStandardWarn()
    {
        var standardViable = !RdpWrapperInstaller.IsThisMachineHomeEdition()
                             || RdpWrapperInstaller.IsWrapperHookInstalled();
        StandardWarn.Visibility = RdoStandard.IsChecked == true && !standardViable
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>Live preview: switches the whole interface immediately without persisting.</summary>
    private void OnLanguagePreview(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string language })
        {
            Loc.SetLanguage(language, persist: false);
        }
    }

    private void LoadSettings()
    {
        var s = _settingsService.Current;
        RdoChild.IsChecked = s.ConnectionMode == ConnectionMode.ChildSession;
        RdoStandard.IsChecked = s.ConnectionMode != ConnectionMode.ChildSession;
        NumWidth.Value = s.DesktopWidth;
        NumHeight.Value = s.DesktopHeight;
        NumColorDepth.Value = s.ColorDepth;
        NumPort.Value = s.RdpPort;
        ChkSmartSizing.IsChecked = s.SmartSizing;
        ChkShortcuts.IsChecked = s.SendSystemShortcutsToRemote;
        ChkAudio.IsChecked = s.AudioRedirected;
        ChkAutoConnect.IsChecked = s.AutoConnect;
        ChkLogoff.IsChecked = s.LogoffOnExit;
        ChkMinimizeTray.IsChecked = s.MinimizeToTray;
        ChkPerformance.IsChecked = s.ShowPerformance;
        ChkHotkeys.IsChecked = s.EnableGlobalHotkey;
        ChkGameMouse.IsChecked = s.GameMouseModeEnabled;
        TxtUsername.Text = s.CloneUsername;
        TxtLaunchPath.Text = s.LaunchProgramPath ?? string.Empty;
        _originalTheme = s.Theme;
        SelectThemeRadio(s.Theme);
        _originalLanguage = s.Language;
        (s.Language == Loc.Chinese ? RdoLangZh : RdoLangEn).IsChecked = true;

        // Assigning an already-checked radio does not raise Checked, so the
        // warning must be applied explicitly for a saved Standard mode.
        UpdateStandardWarn();
    }

    private string _originalTheme = "dark";
    private string _originalLanguage = Loc.English;

    private void SelectThemeRadio(string theme)
    {
        var radio = theme switch
        {
            "amber" => RdoThemeAmber,
            "mint" => RdoThemeMint,
            "pearl" => RdoThemePearl,
            _ => RdoThemeDark,
        };
        radio.IsChecked = true;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Title = Loc.T("Set_DlgTitle"),
            Filter = Loc.T("Set_DlgFilter"),
        };
        if (ofd.ShowDialog() == WinFormsDialogResult.OK)
            TxtLaunchPath.Text = ofd.FileName;
    }

    private bool _saved;
    private bool _clearPassword;

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        // Typing a replacement cancels a pending clear.
        if (!string.IsNullOrEmpty(PbPassword.Password))
        {
            _clearPassword = false;
            SaveError.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClearPassword(object sender, RoutedEventArgs e)
    {
        _clearPassword = true;
        PbPassword.Clear();
        SaveError.Text = Loc.T("Set_ClearPending");
        SaveError.Visibility = Visibility.Visible;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // PasswordBox never displays the stored password; empty means "keep it".
        var newPassword = PbPassword.Password;
        var path = string.IsNullOrWhiteSpace(TxtLaunchPath.Text) ? null : TxtLaunchPath.Text;
        var theme = RdoThemeAmber.IsChecked == true ? "amber"
            : RdoThemeMint.IsChecked == true ? "mint"
            : RdoThemePearl.IsChecked == true ? "pearl" : "dark";
        var language = RdoLangZh.IsChecked == true ? Loc.Chinese : Loc.English;

        try
        {
            // One transaction: connection settings and appearance are persisted
            // together. A failure leaves the committed settings untouched and the
            // dialog open with the user's draft intact.
            _settingsService.Update(s =>
            {
                s.ConnectionMode = RdoChild.IsChecked == true
                    ? ConnectionMode.ChildSession
                    : ConnectionMode.StandardRdp;
                s.DesktopWidth = NumWidth.Value;
                s.DesktopHeight = NumHeight.Value;
                s.ColorDepth = NumColorDepth.Value;
                s.RdpPort = NumPort.Value;
                s.SmartSizing = ChkSmartSizing.IsChecked == true;
                s.SendSystemShortcutsToRemote = ChkShortcuts.IsChecked == true;
                s.AudioRedirected = ChkAudio.IsChecked == true;
                s.AutoConnect = ChkAutoConnect.IsChecked == true;
                s.LogoffOnExit = ChkLogoff.IsChecked == true;
                s.MinimizeToTray = ChkMinimizeTray.IsChecked == true;
                s.ShowPerformance = ChkPerformance.IsChecked == true;
                s.EnableGlobalHotkey = ChkHotkeys.IsChecked == true;
                s.GameMouseModeEnabled = ChkGameMouse.IsChecked == true;
                s.CloneUsername = TxtUsername.Text;
                if (!string.IsNullOrEmpty(newPassword))
                    s.ClonePassword = newPassword;
                s.LaunchProgramPath = path;
                s.Theme = theme;
                s.Language = language;
            }, clearClonePassword: _clearPassword);

            // Apply appearance from the already-committed snapshot (no extra writes).
            ThemeManager.Current.SetTheme(theme, persist: false);
            Loc.SetLanguage(language, persist: false);
            _saved = true;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SaveError.Text = Loc.F("Set_SaveFailed", ex.Message);
            SaveError.Visibility = Visibility.Visible;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        ThemeManager.Current.SetTheme(_originalTheme, persist: false);
        Loc.SetLanguage(_originalLanguage, persist: false);
        _saved = true; // already restored — OnClosing must not restore twice
        DialogResult = false;
        Close();
    }

    /// <summary>Closing via the title-bar X behaves like Cancel: previews (color pack /
    /// language) applied since opening are reverted, so nothing silently leaks.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_saved)
        {
            ThemeManager.Current.SetTheme(_originalTheme, persist: false);
            Loc.SetLanguage(_originalLanguage, persist: false);
        }
        base.OnClosing(e);
    }
}
