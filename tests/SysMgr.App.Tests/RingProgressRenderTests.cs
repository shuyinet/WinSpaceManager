using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SysMgr.App.Controls;
using Xunit;

namespace SysMgr.App.Tests;

public class RingProgressRenderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedRingDrawsLatestValueIncludingAfterIndeterminate(bool indeterminate)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var ring = new RingProgress { Width = 120, Height = 120, ForegroundColor = Brushes.Lime, TrackColor = Brushes.Gray };
                ring.IsIndeterminate = indeterminate;
                ring.Value = 86;
                ring.IsIndeterminate = false;
                ring.Measure(new Size(120, 120));
                ring.Arrange(new Rect(0, 0, 120, 120));
                var bitmap = new RenderTargetBitmap(120, 120, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(ring);
                var pixels = new byte[120 * 120 * 4];
                bitmap.CopyPixels(pixels, 120 * 4, 0);
                var green = 0;
                for (var i = 0; i < pixels.Length; i += 4)
                    if (pixels[i + 1] > 200 && pixels[i + 2] < 50) green++;
                Assert.True(green > 100, $"Only {green} foreground pixels rendered");
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
