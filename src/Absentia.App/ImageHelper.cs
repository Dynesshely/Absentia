using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace Absentia.App;

public static class ImageHelper
{
    public static BitmapSource ToBitmapSource(Mat bgr)
    {
        using var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2BGRA);
        var source = BitmapSource.Create(
            rgba.Width, rgba.Height, 96, 96,
            PixelFormats.Bgra32, null,
            rgba.Data, (int)(rgba.Step() * rgba.Height), (int)rgba.Step());
        source.Freeze();
        return source;
    }
}
