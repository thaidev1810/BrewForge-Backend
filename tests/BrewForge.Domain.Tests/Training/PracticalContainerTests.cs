using BrewForge.Domain.Common;
using BrewForge.Domain.Training;

namespace BrewForge.Domain.Tests.Training;

public sealed class PracticalContainerTests
{
    [Theory]
    [InlineData("recording.mp4")]
    [InlineData("recording.mov")]
    [InlineData("recording.webm")]
    public void Renamed_text_is_not_a_recording(string name) =>
        Assert.Throws<DomainException>(() => PracticalVideo.EnsureContent(name, "not a video"u8));

    [Fact]
    public void Short_prefix_does_not_throw_an_index_exception() =>
        Assert.Throws<DomainException>(() => PracticalVideo.EnsureContent("recording.mp4", [0, 0, 0, 16]));

    [Fact]
    public void Container_and_extension_must_agree()
    {
        byte[] mp4 = [0, 0, 0, 24, .. "ftypisom"u8, 0, 0, 0, 0];
        byte[] mov = [0, 0, 0, 24, .. "ftypqt  "u8, 0, 0, 0, 0];
        byte[] webm = [0x1a, 0x45, 0xdf, 0xa3, .. "webm"u8];
        PracticalVideo.EnsureContent("recording.mp4", mp4);
        PracticalVideo.EnsureContent("recording.mov", mov);
        PracticalVideo.EnsureContent("recording.webm", webm);
        Assert.Throws<DomainException>(() => PracticalVideo.EnsureContent("recording.mov", mp4));
        Assert.Throws<DomainException>(() => PracticalVideo.EnsureContent("recording.mp4", mov));
        Assert.Throws<DomainException>(() => PracticalVideo.EnsureContent("recording.mp4", webm));
    }
}
