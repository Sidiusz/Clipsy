using System.IO;
using Clipsy.Services;
using TextAlignment = Microsoft.UI.Xaml.TextAlignment;
using Xunit;

namespace Clipsy.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "clipsy-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void DebugUnlockStaysInDraftUntilSavedAndResetsToHidden()
    {
        var service = new SettingsService(_dir);
        var initial = service.Settings.Clone();
        var draft = initial.Clone();
        draft.DebugUnlocked = true;
        Assert.False(service.Settings.DebugUnlocked);
        var merged = service.Settings.Clone();
        merged.ApplyChanges(initial, draft);
        Assert.True(service.Replace(merged));
        var reopened = new SettingsService(_dir);
        Assert.True(reopened.Settings.DebugUnlocked);
        Assert.True(reopened.ResetToDefaults());
        Assert.False(new SettingsService(_dir).Settings.DebugUnlocked);
    }

    [Fact]
    public void InputDisplayDefaultsAndLimitsPersist()
    {
        var service = new SettingsService(_dir);
        var o = service.Settings.InputDisplay;
        Assert.False(o.Enabled);
        Assert.Equal(8, o.History);
        Assert.Equal(90, o.Opacity);
        Assert.Equal(1.5, o.Duration);
        service.Settings.InputDisplay = o with { Enabled = true, History = 20, Scale = 250 };
        Assert.True(service.Save());
        Assert.Equal(o with { Enabled = true, History = 16, Scale = 200 }, new SettingsService(_dir).Settings.InputDisplay);
    }

    [Fact]
    public void LegacyCompactStyleFallsBackToDarkAndKeepsScaleAndPosition()
    {
        var options = new InputOptions(Style: 2, Scale: 85, Corner: 3);
        Assert.Equal(options with { Style = 0 }, options.Normalized());
    }

    [Fact]
    public void MouseBadgeStaysFixedAsReadingsChange()
    {
        foreach (int scale in new[] { 50, 100, 200 })
        {
            var options = new InputOptions(Scale: scale);
            var history = new InputHistory(options);
            var idle = InputPainter.Draw(options, history.Snapshot(0, 50));
            foreach (int delta in new[] { 1, -10, 999, -123456 })
            {
                history.Move(delta, -delta);
                var image = InputPainter.Draw(options, history.Snapshot(50, 50));
                Assert.Equal(idle.Width, image.Width);
                Assert.Equal(idle.Height, image.Height);
                Assert.False(idle.Pixels.SequenceEqual(image.Pixels));
            }
        }
    }

    [Fact]
    public void MouseArrowDistinguishesAnglesWithinOneSector()
    {
        var options = new InputOptions(Delta: false, Speed: false);
        var history = new InputHistory(options);
        byte[] Render(int dx, int dy)
        {
            history.Move(dx, dy);
            var rows = history.Snapshot(50, 50);
            Assert.Empty(Assert.Single(rows).Text);
            return InputPainter.Draw(options, rows).Pixels;
        }
        var right = Render(10, 0);
        var down = Render(10, 2);
        Assert.False(right.SequenceEqual(down));
        Assert.False(down.SequenceEqual(Render(10, -2)));
        Assert.False(right.SequenceEqual(Render(0, 0)));
        Assert.True(right.SequenceEqual(Render(25, 0)));
    }

    [Fact]
    public void MouseButtonsShowInHistoryAndLightUpOnlyWhileHeld()
    {
        var history = new InputHistory(new());
        for (int i = 0; i < 5; i++) history.Key(256 + i, $"Mouse {i + 1}", true, 0);
        var rows = history.Snapshot(50, 50);
        Assert.Equal(6, rows.Length);
        Assert.Equal(31, rows[^1].Mouse?.Buttons);
        for (int i = 0; i < 5; i++) history.Key(256 + i, "", false, 60);
        Assert.Equal(0, history.Snapshot(100, 50)[^1].Mouse?.Buttons);
        Assert.Single(history.Snapshot(1560, 50));
    }

    [Fact]
    public void InputDisplayCombinesModifiersIgnoresRepeatAndExpiresAfterRelease()
    {
        var o = new InputOptions();
        var history = new InputHistory(o);
        history.Key(17, "Ctrl", true, 0);
        history.Key(67, "C", true, 10);
        history.Key(67, "C", true, 500);
        history.Move(3, -4);
        var rows = history.Snapshot(3000, 50);
        Assert.Equal(2, rows.Length);
        Assert.Equal("Ctrl + C", rows[0].Text);
        Assert.NotNull(rows[0].HoldTime);
        Assert.True(rows[0].Active);
        Assert.Equal(100d, rows[1].Mouse?.Speed);
        Assert.NotEmpty(InputPainter.Draw(o, rows).Pixels);
        history.Key(67, "", false, 3100);
        history.Key(17, "", false, 3200);
        Assert.False(history.Snapshot(4599, 50)[0].Active);
        Assert.Single(history.Snapshot(4600, 50));
    }

    [Fact]
    public void HeldKeyKeepsItsOwnBlockWithATransparentGapBeforeTimer()
    {
        var options = new InputOptions(Direction: false, Delta: false, Speed: false);
        var history = new InputHistory(options);
        history.Key(32, "Space", true, 0);
        var tap = InputPainter.Draw(options, history.Snapshot(100, 50));
        var held = InputPainter.Draw(options, history.Snapshot(1200, 50));
        Assert.Equal(tap.Height, held.Height);
        Assert.True(held.Width > tap.Width + 5);
        for (int y = 0; y < tap.Height; y++)
        {
            int offset = y * held.Width * 4;
            Assert.True(held.Pixels.AsSpan(offset, tap.Width * 4).SequenceEqual(tap.Pixels.AsSpan(y * tap.Width * 4, tap.Width * 4)));
            Assert.All(held.Pixels.Skip(offset + tap.Width * 4).Take(20), b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public void UnsupportedCodecClearsNvencWhenLoadingExistingSettings()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            """{"SettingsVersion":2,"VideoCodec":"VP9","UseDirectNvenc":true}""");
        Assert.False(new SettingsService(_dir).Settings.UseDirectNvenc);
    }

    [Theory]
    [InlineData("H.264", true)]
    [InlineData("H.265", true)]
    [InlineData("VP9", false)]
    [InlineData("AV1", false)]
    public void DirectNvencRequiresNativeOutputCodec(string codec, bool allowed)
    {
        var service = new SettingsService(_dir);
        service.Settings.UseDirectNvenc = true;
        service.Settings.VideoCodec = codec;
        Assert.True(service.Save());
        Assert.Equal(allowed, service.Settings.UseDirectNvenc);
        Assert.Equal(allowed, new SettingsService(_dir).Settings.UseDirectNvenc);
    }

    [Fact]
    public void DirectNvencIsOptInAndPersists()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"SettingsVersion\":2}");
        var service = new SettingsService(_dir);
        Assert.False(service.Settings.UseDirectNvenc);
        Assert.False(new ScreenRecorderLib.VideoEncoderOptions().UseDirectNvenc);
        var draft = service.Settings.Clone();
        draft.UseDirectNvenc = true;
        service.Settings.ApplyChanges(service.Settings.Clone(), draft);
        Assert.True(service.Save());
        Assert.True(new SettingsService(_dir).Settings.UseDirectNvenc);
        service.Settings.UseDirectNvenc = false;
        Assert.True(service.Save());
        Assert.False(new SettingsService(_dir).Settings.UseDirectNvenc);
    }

    [Fact]
    public void ApplyChangesCopiesOnlyEditedFields()
    {
        var baseline = new AppSettings { ScreenshotFormat = "png", LastScreenshotFolder = @"C:\old" };
        var edited = baseline.Clone();
        edited.ScreenshotFormat = "jpg";

        var live = baseline.Clone();
        live.LastScreenshotFolder = @"D:\new";
        live.ApplyChanges(baseline, edited);

        Assert.Equal("jpg", live.ScreenshotFormat);
        Assert.Equal(@"D:\new", live.LastScreenshotFolder);
    }

    [Fact]
    public void NullStringsAreRestoredToDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            "{\"SettingsVersion\":1,\"TesseractLanguages\":null,\"HotkeyCapture\":null,\"ScreenshotFolder\":null}");

        var svc = new SettingsService(_dir);

        Assert.Equal("", svc.Settings.TesseractLanguages);
        Assert.Equal("PrintScreen", svc.Settings.HotkeyCapture);
        Assert.Null(svc.Settings.ScreenshotFolder);
    }

    [Theory]
    [InlineData("MyMemory", "MyMemory")]
    [InlineData("Google", "Google")]
    [InlineData("Bing", "Bing")]
    public void Version1PreservesTranslationServiceChoice(string saved, string expected)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), $"{{\"SettingsVersion\":1,\"TranslateService\":\"{saved}\"}}");

        var svc = new SettingsService(_dir);

        Assert.Equal(expected, svc.Settings.TranslateService);
    }

    [Fact]
    public void TranslationLanguagesAreValidBeforeOpeningTheOverlay()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"TranslateFrom":" EN ","TranslateTo":"zh-cn"}""");
        var settings = new SettingsService(_dir).Settings;
        Assert.Equal("en", settings.TranslateFrom);
        Assert.Equal("zh-CN", settings.TranslateTo);
        File.WriteAllText(path, """{"TranslateFrom":"","TranslateTo":"auto"}""");
        settings = new SettingsService(_dir).Settings;
        Assert.Equal("auto", settings.TranslateFrom);
        Assert.Equal("ui", settings.TranslateTo);
    }

    [Fact]
    public void GoogleIsTheDefaultForNewOrMissingTranslationSettings()
    {
        Assert.Equal("Google", new SettingsService(_dir).Settings.TranslateService);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{\"SettingsVersion\":2}");
        Assert.Equal("Google", new SettingsService(_dir).Settings.TranslateService);
    }

    [Theory]
    [InlineData("Bing")]
    [InlineData("Google")]
    [InlineData("MyMemory")]
    public void ExistingTranslationServiceIsPreserved(string service)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), $"{{\"SettingsVersion\":2,\"TranslateService\":\"{service}\"}}");
        Assert.Equal(service, new SettingsService(_dir).Settings.TranslateService);
    }

    [Fact]
    public void NewerSettingsFileIsLoadedAndPreserved()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{\"SettingsVersion\":99,\"ScreenshotFormat\":\"webp\",\"FutureOnly\":1}");

        var svc = new SettingsService(_dir);

        Assert.Equal("webp", svc.Settings.ScreenshotFormat);
        Assert.True(File.Exists(path + ".v99"));
    }

    [Fact]
    public void SaveStateDoesNotRaiseSettingsChanged()
    {
        var svc = new SettingsService(_dir);
        int raised = 0;
        svc.SettingsChanged += () => raised++;

        Assert.True(svc.SaveState());
        svc.Flush();
        Assert.Equal(0, raised);
        Assert.True(svc.Save());
        Assert.Equal(1, raised);
    }

    [Fact]
    public void SaveStateIsWrittenByFlush()
    {
        var svc = new SettingsService(_dir);
        svc.Settings.SkippedVersion = "9.9.9";
        Assert.True(svc.SaveState());
        svc.Flush();

        Assert.Equal("9.9.9", new SettingsService(_dir).Settings.SkippedVersion);
    }

    [Fact]
    public void LastTextAlignmentDefaultsToLeftAndSurvivesReload()
    {
        var svc = new SettingsService(_dir);
        Assert.Equal(TextAlignment.Left, svc.Settings.LastTextAlignment);
        foreach (var alignment in new[] { TextAlignment.Center, TextAlignment.Right, TextAlignment.Left })
        {
            svc.Settings.LastTextAlignment = alignment;
            Assert.True(svc.SaveState());
            svc.Flush();
            svc = new SettingsService(_dir);
            Assert.Equal(alignment, svc.Settings.LastTextAlignment);
            Assert.Equal(alignment, AppSettings.DefaultsKeepingState(svc.Settings).LastTextAlignment);
        }
    }

    [Fact]
    public void UnsupportedTextAlignmentResetsToLeft()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"SettingsVersion":2,"LastTextAlignment":123}""");
        Assert.Equal(TextAlignment.Left, new SettingsService(_dir).Settings.LastTextAlignment);
    }

    [Fact]
    public void TextShortcutsLoadFromOlderSettingsAndCanBeReboundAndReset()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"SettingsVersion":2}""");
        var service = new SettingsService(_dir);
        var initial = service.Settings.Clone();
        Assert.Equal("Enter", initial.HotkeyApplyText);
        Assert.Equal("Shift+Enter", initial.HotkeyNewLine);
        Assert.False(HotkeyService.SameBinding(initial.HotkeyApplyText, initial.HotkeyNewLine));

        var draft = initial.Clone();
        draft.HotkeyApplyText = "Ctrl+Enter";
        draft.HotkeyNewLine = "Enter";
        var merged = service.Settings.Clone();
        merged.ApplyChanges(initial, draft);
        Assert.True(service.Replace(merged));
        var reopened = new SettingsService(_dir);
        Assert.Equal("Ctrl+Enter", reopened.Settings.HotkeyApplyText);
        Assert.Equal("Enter", reopened.Settings.HotkeyNewLine);

        Assert.True(reopened.ResetToDefaults());
        var reset = new SettingsService(_dir).Settings;
        Assert.Equal("Enter", reset.HotkeyApplyText);
        Assert.Equal("Shift+Enter", reset.HotkeyNewLine);
    }

    [Fact]
    public void DisallowedHotkeysFallBackToDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            "{\"SettingsVersion\":2,\"HotkeyCapture\":\"A\",\"HotkeyCopy\":\"Escape\",\"HotkeyMicToggle\":\"Win+M\",\"HotkeyRecordSilentSave\":\"F9\",\"HotkeyUndo\":\"\"}");

        var s = new SettingsService(_dir).Settings;

        Assert.Equal("PrintScreen", s.HotkeyCapture);
        Assert.Equal("Ctrl+C", s.HotkeyCopy);
        Assert.Equal("", s.HotkeyMicToggle);
        Assert.Equal("F9", s.HotkeyRecordSilentSave);
        Assert.Equal("", s.HotkeyUndo);
    }

    [Fact]
    public void WronglyTypedFieldDoesNotDiscardTheFile()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "settings.json"),
            "{\"SettingsVersion\":2,\"JpgQuality\":\"high\",\"ScreenshotFormat\":\"PNG\",\"VideoCodec\":\"h.265\",\"SkippedVersion\":\"1.2.3\"}");

        var s = new SettingsService(_dir).Settings;

        Assert.Equal(90, s.JpgQuality);
        Assert.Equal("png", s.ScreenshotFormat);
        Assert.Equal("H.265", s.VideoCodec);
        Assert.Equal("1.2.3", s.SkippedVersion);
    }

    [Fact]
    public void ResetToDefaultsKeepsRuntimeState()
    {
        var svc = new SettingsService(_dir);
        svc.Settings.ScreenshotFormat = "jpg";
        svc.Settings.SkippedVersion = "2.0.0";
        svc.Settings.LastScreenshotFolder = @"C:\shots";
        svc.Settings.OcrEngineOfferShown = true;
        svc.Settings.TranslationNoticeShown = true;

        Assert.True(svc.ResetToDefaults());

        Assert.Equal("png", svc.Settings.ScreenshotFormat);
        Assert.Equal("2.0.0", svc.Settings.SkippedVersion);
        Assert.Equal(@"C:\shots", svc.Settings.LastScreenshotFolder);
        Assert.True(svc.Settings.OcrEngineOfferShown);
        Assert.True(svc.Settings.TranslationNoticeShown);
    }
}
