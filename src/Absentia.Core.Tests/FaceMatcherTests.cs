using Absentia.Core;

namespace Absentia.Core.Tests;

public class FaceMatcherTests
{
    [Fact]
    public void Identical_vectors_similarity_is_one()
    {
        var a = new[] { 0.5f, 0.5f, 0.5f };
        Assert.Equal(1.0, FaceMatcher.Cosine(a, a), 6);
    }

    [Fact]
    public void Orthogonal_vectors_similarity_is_zero()
    {
        Assert.Equal(0.0, FaceMatcher.Cosine([1f, 0f], [0f, 1f]), 6);
    }

    [Fact]
    public void Opposite_vectors_similarity_is_minus_one()
    {
        Assert.Equal(-1.0, FaceMatcher.Cosine([1f, 0f], [-1f, 0f]), 6);
    }

    [Fact]
    public void Mismatched_length_returns_zero()
    {
        Assert.Equal(0.0, FaceMatcher.Cosine([1f, 0f], [1f, 0f, 0f]));
    }

    [Fact]
    public void Average_is_element_wise_mean()
    {
        var avg = FaceMatcher.Average([[0f, 1f], [2f, 3f]]);
        Assert.Equal([1f, 2f], avg);
    }
}
