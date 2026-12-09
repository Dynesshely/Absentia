namespace Absentia.Core;

public sealed class FaceTemplate
{
    public float[] Feature { get; set; } = [];
    public int SampleCount { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public static class FaceMatcher
{
    /// <summary>SFace 输出的余弦相似度。官方推荐阈值 0.363（cosine）。</summary>
    public static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        if (na <= 0 || nb <= 0)
            return 0;

        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static float[] Average(IEnumerable<float[]> features)
    {
        var list = features.ToList();
        if (list.Count == 0)
            return [];

        var dim = list[0].Length;
        var sum = new double[dim];
        foreach (var f in list)
        {
            for (var i = 0; i < dim && i < f.Length; i++)
                sum[i] += f[i];
        }

        var result = new float[dim];
        for (var i = 0; i < dim; i++)
            result[i] = (float)(sum[i] / list.Count);
        return result;
    }
}
