using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Infrastructure.Media;

namespace BrewForge.Api.Tests.Slice11;

[Collection(ApiCollection.Name)]
public sealed class LessonMediaTests(BrewForgeApiFactory factory)
{
    private static readonly byte[] Png =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, 0xDE,
    ];

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] bytes, string name, string type)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        form.Add(file, "file", name);
        return await client.PostAsync("/api/v1/courses/lessons/media", form);
    }

    [Fact]
    public async Task A_trainer_uploads_a_picture_attaches_it_to_a_lesson_and_learners_see_it()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var course = await factory.NewCourseAsync();
        var lessonId = course.GetProperty("modules").EnumerateArray()
            .SelectMany(m => m.GetProperty("lessons").EnumerateArray()).First().GetProperty("id").GetInt64();

        var uploaded = await (await UploadAsync(trainer, Png, "pha-che.png", "image/png")).ShouldBeAsync(HttpStatusCode.Created);
        var url = uploaded.GetProperty("url").GetString()!;
        Assert.StartsWith("/api/v1/media/lessons/", url);
        // No file extension at the end, so a reverse proxy cannot mistake it for one of its own static files.
        Assert.Matches(@"/[0-9a-f]{32}/(png|jpg|pdf)$", url);
        Assert.Equal("IMAGE", uploaded.GetProperty("kind").GetString());

        // Anyone holding the link can load it, as an <img> tag would.
        using var anonymous = factory.CreateClient();
        var served = await anonymous.GetAsync(url);
        // The dotted form still works.
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(System.Text.RegularExpressions.Regex.Replace(url, "/(png|jpg|pdf)$", ".$1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());

        var attached = await (await trainer.PostAsJsonAsync($"/api/v1/lessons/{lessonId}/media",
            new { url, caption = "Thao tác rót" })).ShouldBeAsync(HttpStatusCode.Created);
        var mediaId = attached.GetProperty("id").GetInt64();

        var detail = await factory.GetCourseAsync(course.GetProperty("id").GetInt64());
        var lesson = detail.GetProperty("modules").EnumerateArray()
            .SelectMany(m => m.GetProperty("lessons").EnumerateArray()).Single(l => l.GetProperty("id").GetInt64() == lessonId);
        var media = Assert.Single(lesson.GetProperty("media").EnumerateArray());
        Assert.Equal("Thao tác rót", media.GetProperty("caption").GetString());

        var edited = await (await trainer.PutAsJsonAsync($"/api/v1/lesson-media/{mediaId}", new { caption = "Rót chậm", sortOrder = 3 }))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(3, edited.GetProperty("sortOrder").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await trainer.DeleteAsync($"/api/v1/lesson-media/{mediaId}")).StatusCode);
        await (await trainer.DeleteAsync($"/api/v1/lesson-media/{mediaId}")).ShouldBeErrorAsync(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Only_images_and_pdfs_from_this_server_are_accepted()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        await (await UploadAsync(trainer, [1, 2, 3], "virus.exe", "application/octet-stream"))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);

        var pdf = await (await UploadAsync(trainer, "%PDF-1.4 test"u8.ToArray(), "sop.pdf", "application/pdf"))
            .ShouldBeAsync(HttpStatusCode.Created);
        Assert.Equal("DOCUMENT", pdf.GetProperty("kind").GetString());

        var course = await factory.NewCourseAsync();
        var lessonId = course.GetProperty("modules")[0].GetProperty("lessons")[0].GetProperty("id").GetInt64();
        await (await trainer.PostAsJsonAsync($"/api/v1/lessons/{lessonId}/media", new { url = "https://evil.example/x.png" }))
            .ShouldBeErrorAsync(HttpStatusCode.BadRequest);
        await (await trainer.PostAsJsonAsync("/api/v1/lessons/99999999/media", new { url = pdf.GetProperty("url").GetString() }))
            .ShouldBeErrorAsync(HttpStatusCode.NotFound);

        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);
        await (await UploadAsync(trainee, Png, "a.png", "image/png")).ShouldBeErrorAsync(HttpStatusCode.Forbidden);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/api/v1/media/lessons/2026/01/..%2F..%2Fappsettings.json")).StatusCode);
    }

    [Fact]
    public void Page_citations_are_read_from_lesson_text()
    {
        Assert.Equal([2, 3, 4, 5], PheLaMediaImporter.CitedPages("Khung giờ Re-fill (Trang 2-5)"));
        Assert.Equal([33, 38], PheLaMediaImporter.CitedPages("Phê Xỉu Vani (Trang 33, 38)"));
        Assert.Equal([6, 8], PheLaMediaImporter.CitedPages("[Phê La - Trang 6 & 8] Tại sao"));
        Assert.Empty(PheLaMediaImporter.CitedPages("Không có trang"));
    }

    [Fact]
    public async Task The_media_library_lists_every_file_with_its_course_and_filters_by_course_kind_and_text()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var course = await factory.NewCourseAsync();
        var courseId = course.GetProperty("id").GetInt64();
        var lessonId = course.GetProperty("modules").EnumerateArray()
            .SelectMany(m => m.GetProperty("lessons").EnumerateArray()).First().GetProperty("id").GetInt64();
        var png = await (await UploadAsync(trainer, Png, "thu-vien-anh.png", "image/png")).Content.ReadFromJsonAsync<JsonElement>();
        var pdf = await (await UploadAsync(trainer, "%PDF-1.4\n%%EOF"u8.ToArray(), "so-tay.pdf", "application/pdf"))
            .Content.ReadFromJsonAsync<JsonElement>();
        foreach (var uploaded in new[] { png, pdf })
        {
            await (await trainer.PostAsJsonAsync($"/api/v1/lessons/{lessonId}/media",
                new { url = uploaded.GetProperty("url").GetString(), caption = "Thư viện " + uploaded.GetProperty("fileName").GetString() }))
                .ShouldBeAsync(HttpStatusCode.Created);
        }

        var all = await trainer.GetFromJsonAsync<JsonElement>($"/api/v1/lesson-media?courseId={courseId}");
        Assert.Equal(2, all.GetProperty("total").GetInt32());
        Assert.Equal(courseId, all.GetProperty("items")[0].GetProperty("courseId").GetInt64());
        Assert.Contains(all.GetProperty("courses").EnumerateArray(), c => c.GetProperty("courseId").GetInt64() == courseId);

        var docs = await trainer.GetFromJsonAsync<JsonElement>($"/api/v1/lesson-media?courseId={courseId}&kind=DOCUMENT");
        Assert.Equal(1, docs.GetProperty("total").GetInt32());
        Assert.Equal("DOCUMENT", docs.GetProperty("items")[0].GetProperty("kind").GetString());

        // The search ignores case, also for Vietnamese letters, and looks in captions.
        var found = await trainer.GetFromJsonAsync<JsonElement>($"/api/v1/lesson-media?courseId={courseId}&q=THƯ%20VIỆN%20THU-VIEN");
        Assert.Equal(1, found.GetProperty("total").GetInt32());
        var byName = await trainer.GetFromJsonAsync<JsonElement>($"/api/v1/lesson-media?courseId={courseId}&q=so-tay");
        Assert.Equal(1, byName.GetProperty("total").GetInt32());

        await (await trainer.GetAsync("/api/v1/lesson-media?kind=VIDEO")).ShouldBeAsync(HttpStatusCode.BadRequest);
    }
}
