using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bilbo.Controls;

namespace Bilbo.Tests;

public class ImageLoadTests
{
    [Theory]
    [InlineData(5000, 40, 1000, 8)]   // wide: width capped
    [InlineData(40, 5000, 8, 1000)]   // tall: height capped
    [InlineData(300, 200, 300, 200)]  // small: untouched
    public void Big_images_are_decoded_small_but_report_their_real_size(int w, int h, int shownW, int shownH)
    {
        using var temp = new TempDir();
        var path = Path.Combine(temp.Path, "img.png");
        var pixels = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray8, null, new byte[w * h], w);
        using (var fs = File.Create(path))
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(pixels));
            png.Save(fs);
        }
        var (image, width, height) = PreviewPane.LoadImage(path, 1000);
        Assert.Equal((w, h), (width, height));
        Assert.Equal((shownW, shownH), (image.PixelWidth, image.PixelHeight));
    }
}
