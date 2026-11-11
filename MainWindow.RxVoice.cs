using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using SonarGG.RxVoice;

using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using RadioButton = System.Windows.Controls.RadioButton;

namespace SonarGG;

/// <summary>
/// rxvoice integration (mic noise suppression APO): install/uninstall from the UI, live
/// settings through the shared memory, meters, SonarGG mic presets. Replaces the
/// SteelSeries "ClearCast AI" control path (kept behind HKCU\Software\SonarGG\UseLegacyClearCast=1).
/// </summary>
public partial class MainWindow
{
    private RxVoiceService? _rx;
    private readonly DispatcherTimer _rxPollTimer = new();
    private bool _useLegacyClearCast;
    private bool _rxSyncing;
    private bool _rxInstalling;
    private bool _rxInstalled;
    private string? _rxSlot;
    private bool _rxBundlePresent;
    private DateTime _rxLastSlowPoll = DateTime.MinValue;
    private DateTime _rxLastUiPoll = DateTime.MinValue;
    private DateTime _rxLastInstallAt = DateTime.MinValue;
    private RxVoiceSettings? _rxLastSettings;
    private RxVoiceStatus _rxStatus = RxVoiceStatus.NotMapped;
    private RxPhase _rxPhase = RxPhase.NotInstalled;
    private bool _rxExpertBuilt;
    private readonly Dictionary<uint, (FrameworkElement Editor, TextBlock Value)> _rxExpertRows = new();

    // meters: targets read at ~30 Hz, rendered at 60 fps by MeterTimer_Tick
    private double _rxTIn, _rxTOut, _rxTNs, _rxTGr, _rxIn, _rxOut, _rxNs, _rxGr;

    // "open the mic" probe for users whose mic is not otherwise streaming
    private WasapiCapture? _rxProbe;
    private DateTime _rxProbeStart = DateTime.MinValue;

    private void InitRxVoice()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\SonarGG", false))
                _useLegacyClearCast = k?.GetValue("UseLegacyClearCast") is int v && v == 1;

            LegacyClearCastCard.Visibility = _useLegacyClearCast ? Visibility.Visible : Visibility.Collapsed;
            RxVoiceCard.Visibility = _useLegacyClearCast ? Visibility.Collapsed : Visibility.Visible;
            if (_useLegacyClearCast) return;

            RxVoiceService.Log = App.Log;
            RxVoiceParams.LoadFromDll(new[]
            {
                RxVoiceInstaller.BundledApoDll,
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "rxvoice-apo", "rxvoice_apo.dll"),
            });
            _rx = new RxVoiceService();
            PresetManager.NoiseCancelingHandler = (enabled, mix) =>
            {
                _rx?.Update(s => { s.Enabled = enabled; s.Preset = mix < 0.4f ? 0 : mix < 0.8f ? 1 : 2; });
                RxSyncControls(force: true);
            };

            RefreshMicPresetsCombo();
            RxSlowPoll();
            RxSyncControls(force: true);

            _rxPollTimer.Interval = TimeSpan.FromMilliseconds(33); // ~30 Hz SHM reads
            _rxPollTimer.Tick += RxPollTimer_Tick;
            _rxPollTimer.Start();
        }
        catch (Exception ex)
        {
            App.Log("InitRxVoice error: " + ex);
        }
    }

    private void DisposeRxVoice()
    {
        _rxPollTimer.Stop();
        StopRxProbe();
        _rx?.Dispose();
        _rx = null;
    }

    private string SelectedInputEndpointId() =>
        ComboInputDevice?.SelectedItem is AudioDeviceInfo d ? d.Id : _micEngine.CurrentCaptureDeviceId;

    private string SelectedInputName() =>
        ComboInputDevice?.SelectedItem is AudioDeviceInfo d ? d.Name : "micro par défaut";

    // ------------------------------------------------------------------ polling

    private void RxPollTimer_Tick(object? sender, EventArgs e)
    {
        if (_rx == null || !IsVisible) return;
        var now = DateTime.UtcNow;
        bool micTab = MainTabControl.SelectedItem == TabMic;
        // off the mic tab only the status logic runs (1 Hz)
        if (!micTab && now - _rxLastUiPoll < TimeSpan.FromSeconds(1)) return;

        _rxStatus = _rx.ReadStatus();
        var m = _rxStatus.Meters;
        bool live = _rxStatus.Loaded && _rxStatus.HaveStatus;
        _rxTIn = live ? RxVoiceUiLogic.DbToMeter(m.InPeakDb) : 0;
        _rxTOut = live ? RxVoiceUiLogic.DbToMeter(m.OutPeakDb) : 0;
        _rxTNs = live ? RxVoiceUiLogic.ReductionToMeter(m.NsReductionDb, 40f) : 0;
        _rxTGr = live ? RxVoiceUiLogic.ReductionToMeter(m.GrTotalDb, 30f) : 0;

        if (now - _rxLastSlowPoll > TimeSpan.FromSeconds(2)) RxSlowPoll();
        if (now - _rxLastUiPoll >= TimeSpan.FromMilliseconds(250))
        {
            _rxLastUiPoll = now;
            RxUpdateStatusUi();
            RxSyncControls(force: false);
            if (micTab) RxUpdateMeterTexts(live, m);
        }
        if (_rxProbe != null && now - _rxProbeStart > TimeSpan.FromSeconds(10)) StopRxProbe();
    }

    /// <summary>Install probe (files + HKLM read) and endpoint slot, every 2 s.</summary>
    private void RxSlowPoll()
    {
        if (_rx == null) return;
        _rxLastSlowPoll = DateTime.UtcNow;
        _rxBundlePresent = RxVoiceInstaller.MissingBundleFiles().Count == 0;
        _rxInstalled = _rx.IsInstalled;
        _rxSlot = RxVoiceService.InstalledSlot(SelectedInputEndpointId());
    }

    /// <summary>Called by MeterTimer_Tick (60 fps): smooth bars toward the 30 Hz targets.</summary>
    private void RxRenderMeters()
    {
        if (_rx == null || RxScaleIn == null || MainTabControl.SelectedItem != TabMic) return;
        _rxIn = RxVoiceUiLogic.Smooth(_rxIn, _rxTIn);
        _rxOut = RxVoiceUiLogic.Smooth(_rxOut, _rxTOut);
        _rxNs = RxVoiceUiLogic.Smooth(_rxNs, _rxTNs, 0.3, 0.1);
        _rxGr = RxVoiceUiLogic.Smooth(_rxGr, _rxTGr, 0.3, 0.1);
        RxScaleIn.ScaleX = _rxIn;
        RxScaleOut.ScaleX = _rxOut;
        RxScaleNs.ScaleX = _rxNs;
        RxScaleGr.ScaleX = _rxGr;
    }

    private void RxUpdateMeterTexts(bool live, RxvMeters m)
    {
        var ci = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
        TxtRxIn.Text = live ? m.InPeakDb.ToString("0", ci) + " dB" : "—";
        TxtRxOut.Text = live ? m.OutPeakDb.ToString("0", ci) + " dB" : "—";
        TxtRxNs.Text = live ? "-" + m.NsReductionDb.ToString("0.0", ci) + " dB" : "—";
        TxtRxGr.Text = live ? m.GrTotalDb.ToString("0.0", ci) + " dB" : "—";
        bool voice = live && m.VoiceActive > 0.5f;
        RxVoiceDot.Fill = new SolidColorBrush(voice ? Color.FromRgb(0x10, 0xB9, 0x81) : Color.FromRgb(0x1D, 0x23, 0x33));
        TxtRxVoice.Text = !live ? "Voix : —" : voice ? "Voix détectée" : "Silence (porte douce fermée)";
    }

    private (bool open, TimeSpan openFor) RxMicOpenState()
    {
        var now = DateTime.UtcNow;
        DateTime since = DateTime.MaxValue;
        if (_rxProbe != null) since = _rxProbeStart;
        else if (_micEngine.IsRunning) since = _micEngine.StartedAt;
        if (since == DateTime.MaxValue) return (false, TimeSpan.Zero);
        if (_rxLastInstallAt > since) since = _rxLastInstallAt; // stream must be (re)opened after the install
        return (true, now - since);
    }

    private void RxUpdateStatusUi()
    {
        if (_rx == null) return;
        var settings = _rxLastSettings ?? _rx.GetSettings();
        var (open, openFor) = RxMicOpenState();
        var ui = RxVoiceUiLogic.Compute(_rxBundlePresent, _rxInstalled, _rxInstalling, _rxStatus,
            settings.Enabled, open, openFor, _rxSlot);
        _rxPhase = ui.Phase;

        TxtRxStatus.Text = ui.StatusText;
        RxStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ui.StatusColor));
        BtnRxInstall.Visibility = ui.ShowInstall ? Visibility.Visible : Visibility.Collapsed;
        BtnRxPreview.Visibility = ui.ShowInstall ? Visibility.Visible : Visibility.Collapsed;
        ChkRxRemoveVendor.Visibility = ui.ShowInstall || ui.ShowCompatOffer ? Visibility.Visible : Visibility.Collapsed;
        TxtRxInstallHint.Visibility = ui.ShowInstall ? Visibility.Visible : Visibility.Collapsed;
        BtnRxUninstall.Visibility = ui.ShowUninstall && !_rxInstalling ? Visibility.Visible : Visibility.Collapsed;
        BtnRxCompat.Visibility = ui.ShowCompatOffer ? Visibility.Visible : Visibility.Collapsed;
        BtnRxOpenMic.Visibility = ui.Phase == RxPhase.WaitingForStream && !open ? Visibility.Visible : Visibility.Collapsed;
        PanelRxControls.IsEnabled = ui.ControlsEnabled;
        PanelRxControls.Opacity = ui.ControlsEnabled ? 1.0 : 0.45;
        TglRxVoice.IsEnabled = ui.ControlsEnabled;

        // avoid double processing: SonarGG's own gate/compressor off while rxvoice runs
        if (_micEngine.SetRxVoiceActive(ui.SuppressMicEngineDsp))
        {
            ChkNoiseGate.IsChecked = _micEngine.IsNoiseGateEnabled;   // handlers also update the Sonar APO
            ChkCompressor.IsChecked = _micEngine.IsCompressorEnabled;
            if (!ui.SuppressMicEngineDsp)
            {
                if (_micEngine.IsNoiseGateEnabled) _apo.SetNoiseGate(true, (float)SliderNoiseGate.Value);
                if (_micEngine.IsCompressorEnabled) _apo.SetCaptureCompressor(true, (float)SliderCompressor.Value);
            }
        }
        BannerRxDoubleProcessing.Visibility = ui.SuppressMicEngineDsp ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ settings <-> controls

    /// <summary>Re-reads settings (SHM or settings.txt); refreshes controls if they changed (e.g. rxapo-ctl).</summary>
    private void RxSyncControls(bool force)
    {
        if (_rx == null) return;
        var s = _rx.GetSettings();
        if (!force && _rxLastSettings != null && _rxLastSettings.SameAs(s)) return;
        if (!force && (System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed)) return; // user dragging
        _rxLastSettings = s;
        _rxSyncing = true;
        try
        {
            TglRxVoice.IsChecked = s.Enabled;
            (s.Preset switch { 0 => RbRxLeger, 2 => RbRxFort, _ => RbRxNormal }).IsChecked = true;
            float att = s.Effective(RxVoiceParams.NsAttenLimDb);
            SliderRxAtten.Value = att;
            TxtRxAtten.Text = RxVoiceUiLogic.AttenuationText(att);
            float comp = RxVoiceService.CompressorAmountOf(s);
            SliderRxComp.Value = comp * 100;
            TxtRxComp.Text = comp <= 0 ? "Désactivée" : $"{comp * 100:0} %";
            float gain = s.Effective(RxVoiceParams.OutputGainDb);
            SliderRxGain.Value = gain;
            TxtRxGain.Text = $"{gain:+0.0;-0.0;0} dB";
            bool agc = s.Effective(RxVoiceParams.AgcEnabled) >= 0.5f;
            ChkRxAgc.IsChecked = agc;
            SliderRxAgcTarget.IsEnabled = agc;
            SliderRxAgcTarget.Opacity = agc ? 1.0 : 0.4;
            float tgt = s.Effective(RxVoiceParams.AgcTargetDb);
            SliderRxAgcTarget.Value = tgt;
            TxtRxAgcTarget.Text = $"{tgt:0} dB";
            int eq = (int)MathF.Round(s.Effective(RxVoiceParams.EqPreset));
            (eq switch { 1 => RbRxEq1, 2 => RbRxEq2, 3 => RbRxEq3, _ => RbRxEq0 }).IsChecked = true;
            ChkRxExpander.IsChecked = s.Effective(RxVoiceParams.ExpEnabled) >= 0.5f;
            ChkRxDeesser.IsChecked = s.Effective(RxVoiceParams.DeessEnabled) >= 0.5f;
            if (_rxExpertBuilt) RxSyncExpert(s);
        }
        finally { _rxSyncing = false; }
    }

    private void RxChange(Action<RxVoiceSettings> change)
    {
        if (_rx == null || _rxSyncing || !IsLoaded) return;
        _rxLastSettings = _rx.Update(change);
        if (_rxExpertBuilt) { _rxSyncing = true; try { RxSyncExpert(_rxLastSettings); } finally { _rxSyncing = false; } }
    }

    private void TglRxVoice_Changed(object sender, RoutedEventArgs e)
    {
        if (_rxSyncing || !IsLoaded) return;
        bool on = TglRxVoice.IsChecked == true;
        RxChange(s => s.Enabled = on);
        if (on) _apo.SetClearCastAi(false, 0f); // never stack SteelSeries' ClearCast on top of rxvoice
        RxUpdateStatusUi();
    }

    private void RbRxPreset_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string t && int.TryParse(t, out int p))
        {
            RxChange(s => s.Preset = p);
            RxSyncControls(force: true); // preset changes the effective values shown
        }
    }

    private void SliderRxAtten_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtRxAtten != null) TxtRxAtten.Text = RxVoiceUiLogic.AttenuationText((float)e.NewValue);
        RxChange(s => s.SetOverride(RxVoiceParams.NsAttenLimDb, (float)Math.Round(e.NewValue)));
    }

    private void SliderRxComp_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtRxComp != null) TxtRxComp.Text = e.NewValue <= 0.5 ? "Désactivée" : $"{e.NewValue:0} %";
        RxChange(s => RxVoiceService.SetCompressorAmount(s, (float)(e.NewValue / 100.0)));
    }

    private void SliderRxGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double v = Math.Round(e.NewValue * 2) / 2;
        if (TxtRxGain != null) TxtRxGain.Text = $"{v:+0.0;-0.0;0} dB";
        RxChange(s => s.SetOverride(RxVoiceParams.OutputGainDb, (float)v));
    }

    private void ChkRxAgc_Changed(object sender, RoutedEventArgs e)
    {
        bool on = ChkRxAgc.IsChecked == true;
        if (SliderRxAgcTarget != null) { SliderRxAgcTarget.IsEnabled = on; SliderRxAgcTarget.Opacity = on ? 1.0 : 0.4; }
        RxChange(s => s.SetOverride(RxVoiceParams.AgcEnabled, on ? 1 : 0));
    }

    private void SliderRxAgcTarget_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtRxAgcTarget != null) TxtRxAgcTarget.Text = $"{e.NewValue:0} dB";
        RxChange(s => s.SetOverride(RxVoiceParams.AgcTargetDb, (float)Math.Round(e.NewValue)));
    }

    private void RbRxEq_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string t && int.TryParse(t, out int eq))
            RxChange(s => s.SetOverride(RxVoiceParams.EqPreset, eq));
    }

    private void ChkRxExpander_Changed(object sender, RoutedEventArgs e) =>
        RxChange(s => s.SetOverride(RxVoiceParams.ExpEnabled, ChkRxExpander.IsChecked == true ? 1 : 0));

    private void ChkRxDeesser_Changed(object sender, RoutedEventArgs e) =>
        RxChange(s => s.SetOverride(RxVoiceParams.DeessEnabled, ChkRxDeesser.IsChecked == true ? 1 : 0));

    private void BtnRxResetAll_Click(object sender, RoutedEventArgs e)
    {
        RxChange(s => s.Overrides.Clear());
        RxSyncControls(force: true);
    }

    // ------------------------------------------------------------------ expert mode

    private void ExpRxExpert_Expanded(object sender, RoutedEventArgs e)
    {
        if (_rxExpertBuilt || _rx == null) return;
        TxtRxParamSource.Text = $"{RxVoiceParams.All.Count} paramètres · source : {RxVoiceParams.Source} · « ↺ » = valeur du preset";
        string? group = null;
        foreach (var p in RxVoiceParams.All)
        {
            if (p.Id == RxVoiceParams.Bypass) continue; // driven by the main switch
            if (p.Group != group)
            {
                group = p.Group;
                PanelRxExpert.Children.Add(new TextBlock
                {
                    Text = group.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x55, 0x00)), Margin = new Thickness(0, 10, 0, 4),
                });
            }
            PanelRxExpert.Children.Add(BuildExpertRow(p));
        }
        _rxExpertBuilt = true;
        _rxSyncing = true;
        try { RxSyncExpert(_rxLastSettings ?? _rx.GetSettings()); } finally { _rxSyncing = false; }
    }

    private FrameworkElement BuildExpertRow(RxParamInfo p)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2), ToolTip = $"{p.Name} [{p.Min:G4} .. {p.Max:G4}], défaut {p.Default:G4}" };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock { Text = p.Label, FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(label);
        var value = new TextBlock { FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);

        FrameworkElement editor;
        switch (p.Kind)
        {
            case RxParamKind.Toggle:
                var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
                cb.Checked += (_, _) => RxChange(s => s.SetOverride(p.Id, 1));
                cb.Unchecked += (_, _) => RxChange(s => s.SetOverride(p.Id, 0));
                editor = cb;
                break;
            case RxParamKind.Choice:
                var combo = new ComboBox { Height = 28, FontSize = 11 };
                foreach (var c in p.Choices ?? Array.Empty<string>()) combo.Items.Add(c);
                combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) RxChange(s => s.SetOverride(p.Id, combo.SelectedIndex)); };
                editor = combo;
                break;
            default:
                double range = p.Max - p.Min;
                var sl = new Slider { Minimum = p.Min, Maximum = p.Max, SmallChange = range / 100, LargeChange = range / 10 };
                sl.ValueChanged += (_, ev) =>
                {
                    float v = (float)(range >= 20 ? Math.Round(ev.NewValue) : range >= 2 ? Math.Round(ev.NewValue, 1) : Math.Round(ev.NewValue, 3));
                    value.Text = RxVoiceUiLogic.FormatValue(p, v);
                    RxChange(s => s.SetOverride(p.Id, p.Clamp(v)));
                };
                editor = sl;
                break;
        }
        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);

        var reset = new Button { Content = "↺", Style = (Style)FindResource("ActionButton"), Padding = new Thickness(6, 2, 6, 2), ToolTip = "Revenir à la valeur du preset" };
        reset.Click += (_, _) => { RxChange(s => s.RemoveOverride(p.Id)); RxSyncControls(force: true); };
        Grid.SetColumn(reset, 3);
        grid.Children.Add(reset);

        _rxExpertRows[p.Id] = (editor, value);
        return grid;
    }

    private void RxSyncExpert(RxVoiceSettings s)
    {
        var overrides = s.OverrideMap();
        foreach (var (id, row) in _rxExpertRows)
        {
            var p = RxVoiceParams.Get(id);
            if (p == null) continue;
            float v = s.Effective(id);
            switch (row.Editor)
            {
                case CheckBox cb: cb.IsChecked = v >= 0.5f; break;
                case ComboBox combo: combo.SelectedIndex = Math.Clamp((int)MathF.Round(v), 0, combo.Items.Count - 1); break;
                case Slider sl: sl.Value = v; break;
            }
            row.Value.Text = RxVoiceUiLogic.FormatValue(p, v);
            row.Value.Foreground = new SolidColorBrush(overrides.ContainsKey(id) ? Color.FromRgb(0xFF, 0x55, 0x00) : Color.FromRgb(0xE2, 0xE8, 0xF0));
        }
    }

    // ------------------------------------------------------------------ install / uninstall

    private async Task RxRunInstall(string slot, bool dryRun)
    {
        var missing = RxVoiceInstaller.MissingBundleFiles();
        if (missing.Count > 0)
        {
            MessageBox.Show("Fichiers d'installation manquants dans le dossier de SonarGG :\n\n" + string.Join("\n", missing.Select(f => "drivers\\rxvoice\\" + f)),
                "Suppression de bruit", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string endpoint = SelectedInputEndpointId();
        var opts = new RxInstallOptions
        {
            EndpointId = endpoint,
            RemoveVendorFx = ChkRxRemoveVendor.IsChecked == true,
            Slot = slot,
            DryRun = dryRun,
        };
        if (!dryRun)
        {
            string what = slot == "SFX" ? "en mode compatibilité (SFX)" : "";
            var r = MessageBox.Show(
                $"Installer la suppression de bruit {what} sur « {SelectedInputName()} » ?\n\n" +
                "• Windows va demander l'autorisation administrateur.\n" +
                "• Le son de l'ordinateur sera coupé 2-3 secondes (redémarrage du service audio).\n" +
                (opts.RemoveVendorFx ? "• L'effet du fabricant (Blue VO!CE) sera retiré ; il est sauvegardé et remis à la désinstallation.\n" : "") +
                "• Désinstallable à tout moment depuis cet écran.",
                "Suppression de bruit IA", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;
        }

        await RxRunScript(dryRun ? "Aperçu" : "Installation", p => RxVoiceInstaller.InstallAsync(opts, p), dryRun);
        if (!dryRun) await RxAfterAudioRestart();
    }

    private async Task RxRunScript(string title, Func<Action<string>, Task<RxInstallResult>> run, bool showFullLog)
    {
        _rxInstalling = true;
        RxInstallProgress.Visibility = Visibility.Visible;
        TxtRxInstallLog.Visibility = Visibility.Visible;
        TxtRxInstallLog.Text = title + " : démarrage…";
        BtnRxInstall.IsEnabled = BtnRxUninstall.IsEnabled = BtnRxCompat.IsEnabled = BtnRxPreview.IsEnabled = false;
        RxUpdateStatusUi();
        RxInstallResult res;
        try
        {
            res = await run(line => Dispatcher.InvokeAsync(() => TxtRxInstallLog.Text = line));
        }
        finally
        {
            _rxInstalling = false;
            RxInstallProgress.Visibility = Visibility.Collapsed;
            BtnRxInstall.IsEnabled = BtnRxUninstall.IsEnabled = BtnRxCompat.IsEnabled = BtnRxPreview.IsEnabled = true;
        }
        App.Log($"rxvoice {title}: exit={res.ExitCode} ok={res.Success} log={res.LogPath}");
        if (res.Cancelled) TxtRxInstallLog.Text = $"{title} annulée : autorisation administrateur refusée.";
        else if (res.Success) TxtRxInstallLog.Text = $"{title} terminée ✔  {res.LastLine}";
        else TxtRxInstallLog.Text = $"{title} échouée ✖  {res.LastLine}\nJournal : {res.LogPath}";

        if (showFullLog || (!res.Success && !res.Cancelled))
            ShowRxLog(title, res);
        RxSlowPoll();
        RxUpdateStatusUi();
    }

    private void ShowRxLog(string title, RxInstallResult res)
    {
        var box = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(res.Log) ? "(journal vide)" : res.Log.Replace("RXVOICE_RESULT=OK", "").Replace("RXVOICE_RESULT=FAIL", "").TrimEnd(),
            IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 11, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x1F)), Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(0), Padding = new Thickness(8),
        };
        var w = new Window
        {
            Title = $"Suppression de bruit — {title}" + (res.Success ? "" : " (échec)"),
            Owner = this, Width = 820, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x0B, 0x0E, 0x14)), Content = box,
        };
        w.ShowDialog();
    }

    /// <summary>install/uninstall restarts audiosrv: reopen SonarGG's mic stream so the APO loads.</summary>
    private async Task RxAfterAudioRestart()
    {
        _rxLastInstallAt = DateTime.UtcNow;
        await Task.Delay(2500);
        try
        {
            if (ComboInputDevice.SelectedItem is AudioDeviceInfo dev)
            {
                string? selOut = ComboOutputDevice.SelectedItem is AudioDeviceInfo o ? o.Id : null;
                _micEngine.Start(dev.Id, selOut);
            }
            _peakMeter.Dispose();
            _peakMeter.Initialize();
        }
        catch (Exception ex) { App.Log("rxvoice: reprise du micro apres redemarrage audio: " + ex.Message); }
        _rx?.TryOpen(force: true);
        RxSlowPoll();
        RxSyncControls(force: true);
    }

    private async void BtnRxInstall_Click(object sender, RoutedEventArgs e) => await RxRunInstall("MFX", dryRun: false);
    private async void BtnRxPreview_Click(object sender, RoutedEventArgs e) => await RxRunInstall("MFX", dryRun: true);
    private async void BtnRxCompat_Click(object sender, RoutedEventArgs e) => await RxRunInstall("SFX", dryRun: false);

    private async void BtnRxUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_rx == null) return;
        var r = MessageBox.Show(
            "Désinstaller la suppression de bruit ?\n\nLes réglages audio Windows du micro sont remis exactement comme avant l'installation " +
            "(y compris l'effet du fabricant s'il avait été retiré). Le son sera coupé 2-3 secondes.",
            "Suppression de bruit IA", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (r != MessageBoxResult.OK) return;
        _rx.Dispose(); // release our handle on the section / settings before the files go away
        var rx = new RxVoiceService();
        _rx = rx;
        await RxRunScript("Désinstallation", p => RxVoiceInstaller.UninstallAsync(rx.InstallDir, false, p), showFullLog: false);
        await RxAfterAudioRestart();
    }

    private void BtnRxOpenMic_Click(object sender, RoutedEventArgs e)
    {
        StopRxProbe();
        try
        {
            using var en = new MMDeviceEnumerator();
            string id = SelectedInputEndpointId();
            var dev = string.IsNullOrEmpty(id) ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : en.GetDevice(id);
            _rxProbe = new WasapiCapture(dev);
            _rxProbe.DataAvailable += (_, _) => { };
            _rxProbe.StartRecording();
            _rxProbeStart = DateTime.UtcNow;
            TxtRxInstallLog.Visibility = Visibility.Visible;
            TxtRxInstallLog.Text = "Micro ouvert pendant 10 s : parlez, les vumètres doivent bouger.";
        }
        catch (Exception ex)
        {
            StopRxProbe();
            MessageBox.Show("Impossible d'ouvrir le micro : " + ex.Message, "Suppression de bruit", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopRxProbe()
    {
        if (_rxProbe == null) return;
        try { _rxProbe.StopRecording(); _rxProbe.Dispose(); } catch { }
        _rxProbe = null;
    }

    // ------------------------------------------------------------------ SonarGG mic presets

    private void RefreshMicPresetsCombo(string? select = null)
    {
        _rxSyncing = true;
        try
        {
            ComboMicPresets.Items.Clear();
            foreach (var p in PresetManager.LoadMicPresets()) ComboMicPresets.Items.Add(p);
            if (select != null)
                ComboMicPresets.SelectedItem = ComboMicPresets.Items.Cast<MicPreset>().FirstOrDefault(p => p.Name == select);
        }
        finally { _rxSyncing = false; }
    }

    private void ComboMicPresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rxSyncing || !IsLoaded || ComboMicPresets.SelectedItem is not MicPreset p) return;
        ApplyMicPreset(p);
    }

    private void ApplyMicPreset(MicPreset p)
    {
        if (p.RxVoice != null && _rx != null)
        {
            _rxLastSettings = PresetManager.FromPresetData(p.RxVoice);
            _rx.Apply(_rxLastSettings);
            RxSyncControls(force: true);
        }
        SliderNoiseGate.Value = p.NoiseGateDb;
        ChkNoiseGate.IsChecked = p.NoiseGateEnabled;
        SliderCompressor.Value = p.CompressorDb;
        ChkCompressor.IsChecked = p.CompressorEnabled;
        _micEngine.IsCompressorEnabled = p.CompressorEnabled;
        ChkHighPass.IsChecked = p.HighPassEnabled;
        _micEngine.IsHighPassEnabled = p.HighPassEnabled;
    }

    private void BtnMicPresetSave_Click(object sender, RoutedEventArgs e)
    {
        string? name = PromptText("Enregistrer mes réglages micro", "Nom du réglage :",
            (ComboMicPresets.SelectedItem as MicPreset)?.Name ?? "Mon micro");
        if (string.IsNullOrWhiteSpace(name)) return;
        var preset = new MicPreset
        {
            Name = name.Trim(),
            NoiseGateEnabled = ChkNoiseGate.IsChecked == true,
            NoiseGateDb = (float)SliderNoiseGate.Value,
            CompressorEnabled = ChkCompressor.IsChecked == true,
            CompressorDb = (float)SliderCompressor.Value,
            HighPassEnabled = ChkHighPass.IsChecked == true,
            RxVoice = _rx != null ? PresetManager.ToPresetData(_rx.GetSettings()) : null,
        };
        try
        {
            PresetManager.SaveMicPreset(preset);
            RefreshMicPresetsCombo(preset.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Enregistrement impossible : " + ex.Message, "Réglages micro", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnMicPresetDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ComboMicPresets.SelectedItem is not MicPreset p) return;
        if (MessageBox.Show($"Supprimer le réglage « {p.Name} » ?", "Réglages micro", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        PresetManager.DeleteMicPreset(p.Name);
        RefreshMicPresetsCombo();
    }

    private string? PromptText(string title, string label, string initial)
    {
        var tb = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 12), Padding = new Thickness(6, 4, 6, 4), FontSize = 13 };
        var ok = new Button { Content = "Enregistrer", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annuler", IsCancel = true, Style = (Style)FindResource("ActionButton"), Padding = new Thickness(14, 6, 14, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, Foreground = Brushes.White });
        panel.Children.Add(tb);
        panel.Children.Add(buttons);
        var w = new Window
        {
            Title = title, Owner = this, SizeToContent = SizeToContent.WidthAndHeight, MinWidth = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x24)), Content = panel,
        };
        ok.Click += (_, _) => w.DialogResult = true;
        tb.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true ? tb.Text : null;
    }

    /// <summary>Quick profile buttons: rxvoice part (rxvoice mode only). Returns false in legacy mode.</summary>
    private bool ApplyRxQuickProfile(bool enabled, int preset, int eq)
    {
        if (_useLegacyClearCast || _rx == null) return false;
        RxChange(s =>
        {
            s.Enabled = enabled;
            s.Preset = preset;
            s.SetOverride(RxVoiceParams.EqPreset, eq);
        });
        if (enabled) _apo.SetClearCastAi(false, 0f);
        RxSyncControls(force: true);
        return true;
    }
}
