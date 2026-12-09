using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace Absentia.App;

/// <summary>
/// SFace 封装。OpenCvSharp 4.13 只提供了 FaceDetectorYN，识别部分需要自己用 DNN 跑：
/// 五点仿射对齐到 112×112 → blob((x-127.5)/128, BGR→RGB) → forward → 128 维特征。
/// </summary>
public sealed class SFaceRecognizer : IDisposable
{
    // ArcFace 标准五点参考坐标（112×112），与 OpenCV SFace::alignCrop 保持一致
    private static readonly Point2f[] Reference =
    [
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f),
    ];

    private readonly Net _net;

    public SFaceRecognizer(string modelPath)
    {
        _net = CvDnn.ReadNetFromOnnx(modelPath)
               ?? throw new InvalidOperationException("无法加载 SFace 模型：" + modelPath);
    }

    /// <param name="faceRow">YuNet 输出的一行（1×15）：x,y,w,h,5×关键点,score</param>
    public Mat AlignCrop(Mat frame, Mat faceRow)
    {
        var pts = new Point2f[5];
        for (var i = 0; i < 5; i++)
            pts[i] = new Point2f(faceRow.At<float>(0, 4 + i * 2), faceRow.At<float>(0, 5 + i * 2));

        using var src = InputArray.Create(pts);
        using var dst = InputArray.Create(Reference);
        using var affine = Cv2.EstimateAffinePartial2D(src, dst)!;

        var aligned = new Mat();
        Cv2.WarpAffine(frame, aligned, affine, new Size(112, 112));
        return aligned;
    }

    public float[] Feature(Mat aligned)
    {
        using var blob = CvDnn.BlobFromImage(
            aligned, 1.0 / 128.0, new Size(112, 112), new Scalar(127.5, 127.5, 127.5), true, false);
        _net.SetInput(blob);
        using var output = _net.Forward();

        var count = (int)output.Total();
        var feat = new float[count];
        if (count > 0)
            Marshal.Copy(output.Data, feat, 0, count);
        return feat;
    }

    public void Dispose() => _net.Dispose();
}
