using System.Net;
using System.Net.Http.Headers;
using BrewForge.Api.Tests.Infrastructure;
using static BrewForge.Api.Tests.Infrastructure.AssessmentScenario;

namespace BrewForge.Api.Tests.Slice9;

[Collection(ApiCollection.Name)]
public sealed class EvidenceValidationApiTests(BrewForgeApiFactory factory)
{
    private static readonly byte[] Picture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-audit.png"));

    [Theory]
    [InlineData("jpg", "image/jpeg")]
    [InlineData("webp", "image/webp")]
    public async Task Genuine_supported_images_decode_and_are_served_without_changing_bytes(string extension, string expectedType)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-audit." + extension));
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "synthetic." + extension } };
        var stored = await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form)).ShouldBeAsync(HttpStatusCode.Created);
        using var served = await auditor.GetAsync(stored.GetProperty("url").GetString());
        Assert.Equal(expectedType, served.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes, await served.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(33)]
    [InlineData(80)]
    public async Task Header_only_and_truncated_images_are_rejected_without_creating_a_file(int length)
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        var before = (Directory.Exists(factory.VideoRoot) ? Directory.GetFiles(factory.VideoRoot, "*", SearchOption.AllDirectories).Length : 0);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Picture[..length]), "file", "truncated.png" } };
        await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form)).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        Assert.Equal(before, (Directory.Exists(factory.VideoRoot) ? Directory.GetFiles(factory.VideoRoot, "*", SearchOption.AllDirectories).Length : 0));
    }
    [Theory]
    [InlineData("renamed.png", "not an image")]
    [InlineData("empty.jpg", "")]
    public async Task Non_image_and_empty_evidence_are_rejected_before_storage(string name, string text)
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", name);
        await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Png_content_with_a_jpeg_name_is_rejected()
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Picture), "file", "renamed.jpg" } };
        await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form)).ShouldBeErrorAsync(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Genuine_png_is_stored_and_served_as_its_detected_type_not_the_untrusted_mime()
    {
        using var auditor = await factory.ClientForAsync(TestUsers.Auditor);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Picture);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "technical.png");
        var saved = await (await auditor.PostAsync("/api/v1/branch-audits/evidence", form)).ShouldBeAsync(HttpStatusCode.Created);
        using var response = await auditor.GetAsync(saved.GetProperty("url").GetString());
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Picture, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Practical_recording_cannot_be_renamed_text()
    {
        var learner = await factory.NewEligibleLearnerAsync();
        await (await factory.UploadPracticalVideoAsync(learner, content: "not a video"u8.ToArray()))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(1024)]
    public async Task Truncated_video_container_leaves_no_attachment_or_orphan(int length)
    {
        var learner = await factory.NewEligibleLearnerAsync();
        var before = Directory.Exists(factory.VideoRoot) ? Directory.GetFiles(factory.VideoRoot, "*", SearchOption.AllDirectories).Length : 0;
        await (await factory.UploadPracticalVideoAsync(learner, content: SampleVideo[..length]))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        var after = Directory.Exists(factory.VideoRoot) ? Directory.GetFiles(factory.VideoRoot, "*", SearchOption.AllDirectories).Length : 0;
        Assert.Equal(before, after);
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var listed = await trainer.GetAsync(learner.Url + "/practical-videos");
        Assert.Equal("[]", await listed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("mp4", "video/mp4")]
    [InlineData("mov", "video/quicktime")]
    [InlineData("webm", "video/webm")]
    [InlineData("streaming.webm", "video/webm")]
    public async Task Genuine_video_containers_are_stored_with_canonical_type_and_exact_bytes(string extension, string expectedType)
    {
        var learner = await factory.NewEligibleLearnerAsync();
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-practical." + extension));
        var stored = await (await factory.UploadPracticalVideoAsync(learner, fileName: "synthetic." + extension, content: bytes)).ShouldBeAsync(HttpStatusCode.Created);
        Assert.Equal(expectedType, stored.GetProperty("contentType").GetString());
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var response = await trainer.GetAsync("/api/v1/practical-videos/" + stored.GetProperty("id").GetInt64());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
    }
}
