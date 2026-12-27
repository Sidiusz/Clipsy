using Clipsy.Localization;
using Clipsy.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Clipsy.Views.Settings;

public sealed partial class SettingsWindow
{
    private static string WithDefault(string key, object value)
    {
        if (value is bool enabled) value = Strings.Get(enabled ? "SettingOn" : "SettingOff");
        return Strings.Get(key) + "\n" + string.Format(Strings.Get("SettingDefault"), value);
    }

    private string? _displayLanguage;

    private void ApplyLocalization()
    {
        var defaults = new AppSettings();
        NavGeneralLabel.Text  = Strings.Get("TabGeneral");
        NavCaptureLabel.Text  = Strings.Get("TabCapture");
        NavVideoLabel.Text    = Strings.Get("TabVideo");
        NavOcrLabel.Text      = Strings.Get("TabOcr");
        NavGifLabel.Text      = Strings.Get("TabGif");
        NavHotkeysLabel.Text       = Strings.Get("TabHotkeys");
        NavNotificationsLabel.Text = Strings.Get("TabNotifications");
        NavInfoLabel.Text          = Strings.Get("TabInfo");
        NavDebugLabel.Text = HdrDebug.Text = Strings.Get("TabDebug");
        InputHeader.Content = Strings.Get("InputDisplay");
        InputRecordLabel.Text = Strings.Get("InputRecord");
        InputPreviewLabel.Text = Strings.Get("InputPreview");
        InputBackgroundLabel.Text = Strings.Get("InputBackground");
        InputStyleDark.Content = Strings.Get("InputDark");
        InputStyleLight.Content = Strings.Get("InputLight");
        InputDark.Content = Strings.Get("InputBlack");
        InputLight.Content = Strings.Get("InputWhite");
        InputGradient.Content = Strings.Get("InputGradient");
        InputPrivacy.Text = Strings.Get("InputPrivacy");
        InputPlayLabel.Text = Strings.Get(_simulation.IsRunning ? "InputStop" : "InputPlay");
        InputKeysLabel.Text = Strings.Get("InputKeys");
        InputHoldLabel.Text = Strings.Get("InputHold");
        InputClicksLabel.Text = Strings.Get("InputClicks");
        InputDirectionLabel.Text = Strings.Get("InputDirection");
        InputDeltaLabel.Text = Strings.Get("InputDelta");
        InputSpeedLabel.Text = Strings.Get("InputSpeed");
        InputAppearanceHeader.Content = Strings.Get("InputAppearance");
        InputScaleLabel.Text = Strings.Get("InputScale");
        InputOpacityLabel.Text = Strings.Get("InputOpacity");
        InputDurationLabel.Text = Strings.Get("InputDuration");
        InputHistoryLabel.Text = Strings.Get("InputHistory");
        InputStyleLabel.Text = Strings.Get("InputStyle");
        InputPositionLabel.Text = Strings.Get("InputPosition");
        InputBL.Content = Strings.Get("InputBL");
        InputBR.Content = Strings.Get("InputBR");
        InputTL.Content = Strings.Get("InputTL");
        InputTR.Content = Strings.Get("InputTR");
        InputSeconds.Text = Strings.Get("InputSeconds");

        if (TitleBarSubtitle != null) TitleBarSubtitle.Text = Strings.Get("TitleBarSubtitle");
        if (LblTipHeader != null)     LblTipHeader.Text    = Strings.Get("TipLabel");
        if (LblTip != null)           LblTip.Text          = CurrentTipText();

        HdrGeneral.Text  = Strings.Get("TabGeneral");
        HdrCapture.Text  = Strings.Get("TabCapture");
        HdrVideo.Text    = Strings.Get("TabVideo");
        HdrOcr.Text      = Strings.Get("TabOcr");
        HdrGif.Text      = Strings.Get("TabGif");
        HdrHotkeys.Text       = Strings.Get("TabHotkeys");
        HdrNotifications.Text = Strings.Get("TabNotifications");
        SubNotifications.Text = Strings.Get("SubNotifications");

        SubGeneral.Text  = Strings.Get("SubGeneral");
        SubCapture.Text  = Strings.Get("SubCapture");
        SubVideo.Text    = Strings.Get("SubVideo");
        SubOcr.Text      = Strings.Get("SubOcr");
        SubGif.Text      = Strings.Get("SubGif");

        HelperLanguage.Text  = Strings.Get("HelperLanguage");
        HelperTheme.Text     = Strings.Get("HelperTheme");
        HelperOcr.Text       = Strings.Get("HelperOcr");
        LblTessLang.Text     = Strings.Get("LblTessLang");
        var (tessMin, tessMax) = TessdataService.ApproxSizeRangeMb();
        HelperTessLang.Text  = string.Format(Strings.Get("HelperTessLang"), tessMin, tessMax, Strings.Get("UnitMB"));
        // Tess rows carry localized Install/Delete button text; rebuild so a
        // language switch re-renders them instead of keeping the old language.
        // Not mid-download: a rebuilt row would lose its progress and never show as installed.
        if (TranslateFromBox.Items.Count != 0 && _tessDownloadCts.Count == 0) BuildTessLangRows();
        LblTranslateService.Text = Strings.Get("LblTranslateService");
        HelperTranslation.Text   = Strings.Get("HelperTranslation");
        LblTranslateFrom.Text    = Strings.Get("LblTranslateFrom");
        HelperTranslateFrom.Text = Strings.Get("HelperTranslateFrom");
        LblTranslateTo.Text      = Strings.Get("LblTranslateTo");
        HelperTranslateTo.Text   = Strings.Get("HelperTranslateTo");
        if (TranslateFromBox.Items.Count != 0) BuildTranslateLangDropdowns();
        HelperRemember.Text  = WithDefault("HelperRemember", defaults.RememberLastFolder);
        HelperCodec.Text    = Strings.Get("HelperCodec");
        HelperBitrate.Text  = WithDefault("HelperBitrate", string.Format(Strings.Get("BitrateMbps"), defaults.VideoBitrateMbps));
        HelperGifColors.Text= WithDefault("HelperGifColors", defaults.GifColors);
        HelperGifFps.Text   = WithDefault("HelperGifFps", defaults.GifFps);
        HelperGifDither.Text= WithDefault("HelperGifDither", defaults.GifDither);

        LblLanguage.Text         = Strings.Get("LblLanguage");
        LblTheme.Text            = Strings.Get("LblTheme");
        LblStorage.Content            = Strings.Get("LblStorage");
        LblCaptureScreenshots.Content = Strings.Get("LblCaptureScreenshots");
        LblCaptureOverlay.Content     = Strings.Get("LblCaptureOverlay");
        LblRecordingOutput.Content    = Strings.Get("LblRecordingOutput");
        LblRecordingAudio.Content     = Strings.Get("LblRecordingAudio");
        LblRecordingEncoder.Content   = Strings.Get("LblRecordingEncoder");
        LblOcrEngine.Text        = Strings.Get("LblOcrEngine");
        LblScreenshotFolder.Text = Strings.Get("LblScreenshotFolder");
        LblVideoFolder.Text      = Strings.Get("LblVideoFolder");
        LblRememberFolder.Text   = Strings.Get("LblRememberFolder");
        LblAutostart.Text        = Strings.Get("LblAutostart");
        HelperAutostart.Text     = Strings.Get("HelperAutostart");
        LblScreenshotFormat.Text    = Strings.Get("LblScreenshotFormat");
        LblScreenshotCursor.Text    = Strings.Get("LblScreenshotCursor");
        HelperScreenshotCursor.Text = WithDefault("HelperScreenshotCursor", defaults.CaptureScreenshotCursor);
        LblModernCapture.Text       = Strings.Get("LblModernCapture");
        HelperModernCapture.Text    = WithDefault("HelperModernCapture", defaults.ModernScreenshotCapture);
        LegacyCaptureWarningText.Text = Strings.Get("LegacyCaptureWarning");
        LblDynamicIslands.Text      = Strings.Get("LblDynamicIslands");
        HelperDynamicIslands.Text   = Strings.Get("HelperDynamicIslands");
        LblEyedropperMod.Text          = Strings.Get("LblEyedropperMod");
        HelperEyedropperMod.Text       = Strings.Get("HelperEyedropperMod");
        EyedropperModCustom.Content    = Strings.Get("OptEyedropperCustom");
        LblEyedropperCopyHex.Text      = Strings.Get("LblEyedropperCopyHex");
        HelperEyedropperCopyHex.Text   = Strings.Get("HelperEyedropperCopyHex");
        LblVideoFormat.Text         = Strings.Get("LblVideoFormat");
        LblVideoCursor.Text         = Strings.Get("LblVideoCursor");
        LblDirectNvenc.Text         = Strings.Get("LblDirectNvenc");
        HelperDirectNvenc.Text      = WithDefault("HelperDirectNvenc", defaults.UseDirectNvenc);
        UpdateDirectNvencAvailability();
        HelperVideoCursor.Text      = WithDefault("HelperVideoCursor", defaults.CaptureVideoCursor);
        LblJpgQuality.Text       = Strings.Get("LblJpgQuality");
        LblAfterSave.Text        = Strings.Get("LblAfterSave");
        HelperAfterSave.Text     = Strings.Get("HelperAfterSave");
        LblUpdates.Text          = Strings.Get("LblUpdates");
        HelperUpdates.Text       = Strings.Get("HelperUpdates");
        LblAutoDownload.Text     = Strings.Get("LblAutoDownload");
        HelperAutoDownload.Text  = Strings.Get("HelperAutoDownload");
        LblAppManagement.Content = Strings.Get("LblAppManagement");
        LblNotifyMaster.Text     = Strings.Get("LblNotifyMaster");
        LblNotifyDuration.Text   = Strings.Get("LblNotifyDuration");
        HelperNotifyDuration.Text = WithDefault("HelperNotifyDuration", string.Format(Strings.Get("DurationSeconds"), defaults.NotificationDurationSeconds));
        UpdateNotifyDurationLabel();
        LblNotifyScreenshot.Text = Strings.Get("LblNotifyScreenshot");
        LblNotifyVideo.Text      = Strings.Get("LblNotifyVideo");
        LblNotifyClipboard.Text  = Strings.Get("LblNotifyClipboard");
        LblNotifyErrors.Text     = Strings.Get("LblNotifyErrors");
        LblNotifyUpdate.Text     = Strings.Get("LblNotifyUpdate");
        LblNotifyHints.Text      = Strings.Get("LblNotifyHints");

        if (LblAuthor != null)        LblAuthor.Text        = Strings.Get("LblAuthorHeader");
        if (LblMit != null)           LblMit.Text           = Strings.Get("LblMit");
        if (LblLinksLine != null)     LblLinksLine.Text     = Strings.Get("LblLinksLine");
        if (LinkWebsite != null)
        {
            LinkWebsite.Content = Strings.Get("BtnWebsite");
            LinkWebsite.NavigateUri = new Uri(Strings.Lang == "ru" ? "https://sidiusz.github.io/Clipsy/ru/" : "https://sidiusz.github.io/Clipsy/");
        }
        if (LblLikeClipsy != null)    LblLikeClipsy.Text    = Strings.Get("LblLikeClipsy");
        if (LblLikeClipsyHint != null) LblLikeClipsyHint.Text = Strings.Get("LblLikeClipsyHint");
        if (LblStarBtn != null)       LblStarBtn.Text       = Strings.Get("BtnStar");
        LangAuto.Content   = Strings.Get("OptAuto");
        LangEn.Content     = Strings.Get("OptEnglish");
        LangRu.Content     = Strings.Get("OptRussian");
        ThemeBtnAutoLabel.Text  = Strings.Get("OptAuto");
        ThemeBtnDarkLabel.Text  = Strings.Get("OptDark");
        ThemeBtnLightLabel.Text = Strings.Get("OptLight");
        var defaultSuffix = " " + Strings.Get("SuffixDefault");
        OcrTesseract.Content = Strings.Get("OptTesseract");
        OcrPpOcrV5.Content = Strings.Get("OptPpOcrV5") + defaultSuffix;
        if (TranslateFromBox.Items.Count != 0 && _ppOcrDownloadCts.Count == 0) BuildPpOcrModelRows();
        OcrWinRt.Content   = Strings.Get("OptWinRtOcr");
        TrSvcBing.Content     = Strings.Get("OptBing");
        TrSvcGoogle.Content   = Strings.Get("OptGoogle") + defaultSuffix;
        TrSvcMyMemory.Content = Strings.Get("OptMyMemory");
        FmtPng.Content     = Strings.Get("OptPngLossless");
        FmtJpg.Content     = Strings.Get("OptJpgSmaller");
        FmtWebp.Content    = Strings.Get("OptWebpPreview");
        VidFmtMp4.Content  = Strings.Get("OptVidMp4");
        VidFmtAvi.Content  = Strings.Get("OptVidAvi");
        VidFmtMkv.Content  = Strings.Get("OptVidMkv");
        VidFmtGif.Content  = Strings.Get("OptVidGif");
        AfterNothing.Content   = Strings.Get("OptDoNothing");
        AfterOpenFile.Content  = Strings.Get("OptOpenFile");
        AfterOpenFolder.Content= Strings.Get("OptOpenFolder");
        UpdHourly.Content  = Strings.Get("OptHourly");
        UpdDaily.Content   = Strings.Get("OptDaily");
        UpdWeekly.Content  = Strings.Get("OptWeekly");
        UpdMonthly.Content = Strings.Get("OptMonthly");
        UpdNever.Content   = Strings.Get("OptNever");

        if (LblSettingsHeader != null) LblSettingsHeader.Text = Strings.Get("SettingsHeader");
        if (LblColAction != null)      LblColAction.Text  = Strings.Get("SectionLabelAction");
        if (LblColBinding != null)     LblColBinding.Text = Strings.Get("SectionLabelBinding");
        HelperVideoFormat.Text = Strings.Get("HelperVideoFormat");
        LblCodecH264Desc.Text  = Strings.Get("CodecH264Desc");
        LblCodecH265Desc.Text  = Strings.Get("CodecH265Desc");
        LblCodecVp9Desc.Text   = Strings.Get("CodecVp9Desc");
        LblCodecAv1Desc.Text   = Strings.Get("CodecAv1Desc");
        LblCodec.Text      = Strings.Get("LblCodec");
        LblResolution.Text = Strings.Get("LblResolution");
        ResBtnOriginal.Content = Strings.Get("OptResNative");
        LblVideoFps.Text = Strings.Get("LblVideoFps");
        HelperVideoFps.Text = WithDefault("HelperVideoFps", defaults.VideoFramerate);
        FpsBtnNative.Content = Strings.Get("OptResNative");
        LblBitrate.Text    = Strings.Get("LblBitrate");
        LblRegionNote.Text = WithDefault("LblRegionNote", defaults.VideoResolution);
        LblMicEnabled.Text  = Strings.Get("LblMicEnabled");
        LblWindowAudio.Text = Strings.Get("LblWindowAudio");
        HelperWindowAudio.Text = WithDefault("HelperWindowAudio", defaults.WindowAudio == "app");
        HelperMic.Text      = WithDefault("HelperMic", defaults.MicrophoneEnabled);
        LblMicDevice.Text   = Strings.Get("LblMicDevice");
        HelperMicDevice.Text = Strings.Get("HelperMicDevice");
        UpdateFfmpegSection();

        LblGifColors.Text  = Strings.Get("LblGifColors");
        LblGifFps.Text     = Strings.Get("LblGifFps");
        LblGifDither.Text = Strings.Get("LblGifDither");

        LblHotkeyHint.Text = Strings.Get("LblHotkeyHint");

        ScreenshotFolderPick.Content = Strings.Get("BtnBrowse");
        VideoFolderPick.Content      = Strings.Get("BtnBrowse");
        BtnCheckNowText.Text         = Strings.Get("BtnCheckNow");
        BtnChangelogText.Text        = Strings.Get("BtnChangelog");
        BtnReset.Content             = Strings.Get("BtnReset");
        BtnClose.Content             = Strings.Get("BtnClose");
        BtnSave.Content              = Strings.Get("BtnSave");

        // Rebuild hotkey rows with localized labels (preserves bindings).
        var wasLoading = _loading;
        _loading = true;
        if (_hotkeyRows.Count != 0) BuildHotkeyRows();

        // ComboBox caches the selected item's rendered content; toggle
        // SelectedIndex so the collapsed display re-renders the new text.
        RefreshComboDisplay(LangBox);
        RefreshComboDisplay(ScreenshotFormatBox);
        RefreshComboDisplay(AfterSaveBox);
        RefreshComboDisplay(EyedropperModBox);
        RefreshComboDisplay(UpdateIntervalBox);
        RefreshComboDisplay(VideoFormatBox);
        RefreshComboDisplay(OcrEngineBox);
        RefreshComboDisplay(TranslateServiceBox);
        _loading = wasLoading;
        UpdateSidebarWidth();
        RenderUpdateStatus();
        _displayLanguage = Strings.Lang;
    }

    private void UpdateSidebarWidth()
    {
        if (SidebarColumn == null) return;
        double maxTextWidth = 0;
        foreach (var text in new[]
        {
            Strings.Get("TabGeneral"), Strings.Get("TabCapture"), Strings.Get("TabVideo"),
            Strings.Get("TabOcr"), Strings.Get("TabGif"), Strings.Get("TabHotkeys"),
            Strings.Get("TabNotifications"), Strings.Get("TabInfo"), Strings.Get("TabDebug")
        })
        {
            var probe = new TextBlock { Text = text, FontSize = 13, FontFamily = NavGeneralLabel.FontFamily };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            maxTextWidth = System.Math.Max(maxTextWidth, probe.DesiredSize.Width);
        }
        // 28 px icon column + dirty-dot column + template margins/padding/accent + a small trailing safety gap.
        double width = System.Math.Clamp(System.Math.Ceiling(maxTextWidth + 68 + NavDotWidth), 200, 300);
        SidebarColumn.Width = new GridLength(width);
    }

    private static void RefreshComboDisplay(ComboBox? cb)
    {
        if (cb == null) return;
        int idx = cb.SelectedIndex;
        if (idx < 0) return;
        cb.SelectedIndex = -1;
        cb.SelectedIndex = idx;
    }
}
