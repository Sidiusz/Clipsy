using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Clipsy.Services;
using Xunit;

namespace Clipsy.Tests;

public class RecordingSaveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_retries_sharing_violation_and_preserves_source_on_timeout(bool release)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string dest = Path.Combine(directory.FullName, "video.mp4");
            string source = FFmpegService.PartialPath(dest);
            File.WriteAllText(source, "complete");
            using var reader = File.OpenRead(source);
            var save = RecordingFile.FinalizeAsync(source, dest, release ? 5000 : 150);
            if (release)
            {
                await Task.Delay(250);
                reader.Dispose();
                await save;
                Assert.Equal("complete", File.ReadAllText(dest));
                Assert.False(File.Exists(source));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(() => save);
                Assert.Equal("complete", File.ReadAllText(source));
                Assert.False(File.Exists(dest));
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Save_waits_for_the_recorder_to_release_its_file()
    {
        var path = Path.GetTempFileName();
        try
        {
            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _ = Task.Delay(400).ContinueWith(_ => held.Dispose());
            var sw = Stopwatch.StartNew();
            Assert.True(await RecordingController.WaitUntilReleasedAsync(path, 10_000));
            Assert.InRange(sw.ElapsedMilliseconds, 300, 5_000);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Save_gives_up_on_a_file_that_stays_locked()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.False(await RecordingController.WaitUntilReleasedAsync(path, 300));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Missing_file_is_not_waited_for()
    {
        var sw = Stopwatch.StartNew();
        Assert.False(await RecordingController.WaitUntilReleasedAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".mp4"), 10_000));
        Assert.True(sw.ElapsedMilliseconds < 1_000);
    }

    // The overlay drops its boost shortly after it appears; a recording started from it must keep its own.
    [Fact]
    public void Recording_keeps_the_priority_boost_until_it_ends()
    {
        CapturePriority.BeginRecording();
        try
        {
            Assert.True(CapturePriority.IsBoosted);
            CapturePriority.Restore();
            Assert.True(CapturePriority.IsBoosted);
        }
        finally { CapturePriority.EndRecording(); }
        Assert.False(CapturePriority.IsBoosted);
    }
}
