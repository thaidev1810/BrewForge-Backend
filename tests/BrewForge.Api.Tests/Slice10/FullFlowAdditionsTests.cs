using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BrewForge.Api.Tests.Infrastructure;

namespace BrewForge.Api.Tests.Slice10;

/// <summary>Integration coverage for full-flow endpoints connecting frontend workflows.</summary>
[Collection(ApiCollection.Name)]
public sealed class FullFlowAdditionsTests(BrewForgeApiFactory factory)
{
    private static string Unique() => $"F{Guid.NewGuid():N}"[..10].ToUpperInvariant();

    [Fact]
    public async Task User_can_change_their_own_password_and_login_with_the_new_one()
    {
        var username = $"pw_{Guid.NewGuid():N}"[..14];
        const string oldPass = "Old-Passw0rd!";
        const string newPass = "New-Passw0rd!";

        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        await (await admin.PostAsJsonAsync("/api/v1/users", new
        {
            username,
            email = $"{username}@brewforge.test",
            password = oldPass,
            fullName = "Password Changer",
            role = "RD_SPECIALIST",
        })).ShouldBeAsync(HttpStatusCode.Created);

        var session = await factory.LoginAsync(username, oldPass);
        using var me = factory.CreateClient();
        me.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        var bad = await me.PostAsJsonAsync("/api/v1/auth/change-password", new
        {
            currentPassword = "Wrong-Password",
            newPassword = newPass,
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var changed = await me.PostAsJsonAsync("/api/v1/auth/change-password", new
        {
            currentPassword = oldPass,
            newPassword = newPass,
        });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        using var anon = factory.CreateClient();
        var oldLogin = await anon.PostAsJsonAsync("/api/v1/auth/login", new { username, password = oldPass });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var newSession = await factory.LoginAsync(username, newPass);
        Assert.False(string.IsNullOrWhiteSpace(newSession.AccessToken));
    }

    [Fact]
    public async Task My_notifications_and_user_directory_respect_caller_scope()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        var notifications = await (await trainer.GetAsync("/api/v1/me/notifications?page=1&size=10"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(notifications.GetProperty("page").GetInt32() == 1);
        Assert.True(notifications.TryGetProperty("items", out _));

        var allTrainees = await (await trainer.GetAsync("/api/v1/user-directory?role=TRAINEE"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(allTrainees.GetArrayLength() >= 4);

        var b01 = await factory.BranchIdAsync("B01");
        using var branchManager = await factory.ClientForAsync(TestUsers.BranchManager);
        var scoped = await (await branchManager.GetAsync("/api/v1/user-directory"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(scoped.GetArrayLength() >= 2);
        foreach (var item in scoped.EnumerateArray())
        {
            Assert.Equal(b01, item.GetProperty("branchId").GetInt64());
        }
    }

    [Fact]
    public async Task Recipe_metadata_can_be_updated_discontinued_and_reactivated()
    {
        using var specialist = await factory.ClientForAsync(TestUsers.RdSpecialist);
        using var manager = await factory.ClientForAsync(TestUsers.RdManager);

        var created = await (await specialist.PostAsJsonAsync("/api/v1/recipes", new
        {
            recipeCode = Unique(),
            name = "Seasonal Citrus Brew",
            category = "TEA",
            origin = "NEW",
        })).ShouldBeAsync(HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();

        var updated = await (await specialist.PutAsJsonAsync($"/api/v1/recipes/{id}", new
        {
            name = "Seasonal Pomelo Brew",
            category = "COFFEE",
        })).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("Seasonal Pomelo Brew", updated.GetProperty("name").GetString());
        Assert.Equal("COFFEE", updated.GetProperty("category").GetString());

        var discontinued = await (await manager.PostAsync($"/api/v1/recipes/{id}/discontinue", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("DISCONTINUED", discontinued.GetProperty("status").GetString());

        var reactivated = await (await manager.PostAsync($"/api/v1/recipes/{id}/activate", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("ACTIVE", reactivated.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Draft_course_questions_can_be_edited_or_removed_and_courses_can_be_archived()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var trainingManager = await factory.ClientForAsync(TestUsers.TrainingManager);

        var course = await factory.NewCourseAsync();
        var courseId = course.Id();
        var firstModuleId = course.GetProperty("modules")[0].Id();

        var q1 = await factory.AddQuestionAsync(courseId, firstModuleId);
        var q2 = await factory.AddQuestionAsync(courseId, firstModuleId);
        var q1Id = q1.Id();
        var q2Id = q2.Id();

        var edited = await (await trainer.PutAsJsonAsync($"/api/v1/quiz-questions/{q1Id}", new
        {
            courseModuleId = firstModuleId,
            questionText = "Updated module question?",
            options = new[]
            {
                new { key = "A", text = "Wrong" },
                new { key = "B", text = "Correct updated" },
            },
            correctOption = "B",
        })).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("Updated module question?", edited.GetProperty("questionText").GetString());
        Assert.Equal("B", edited.GetProperty("correctOption").GetString());

        var deleted = await trainer.DeleteAsync($"/api/v1/quiz-questions/{q2Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var publishedCourse = await factory.NewPublishedCourseAsync();
        var archived = await (await trainingManager.PostAsync($"/api/v1/courses/{publishedCourse.Id()}/archive", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("ARCHIVED", archived.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Trainer_can_ai_populate_course_lessons_and_quiz_then_submit_and_approve()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var manager = await factory.ClientForAsync(TestUsers.TrainingManager);

        var course = await factory.NewCourseAsync();
        var courseId = course.Id();

        var populated = await (await trainer.PostAsync($"/api/v1/courses/{courseId}/ai-populate", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);

        Assert.Equal(7, populated.GetProperty("quiz").GetProperty("questionCount").GetInt32());
        Assert.True(populated.GetProperty("practicalChecklist").GetArrayLength() > 0);
        foreach (var mod in populated.GetProperty("modules").EnumerateArray())
        {
            Assert.Equal("COMPLETE", mod.GetProperty("state").GetString());
            Assert.True(mod.GetProperty("lessons").GetArrayLength() > 0);
        }

        var submitted = await (await trainer.PostAsync($"/api/v1/courses/{courseId}/submit", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("PENDING_APPROVAL", submitted.GetProperty("state").GetString());

        var approved = await (await manager.PostAsync($"/api/v1/courses/{courseId}/approve", content: null))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("PUBLISHED", approved.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Intelligence_models_sensory_twin_and_finance_optimization_return_valid_predictions()
    {
        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);
        using var branchManager = await factory.ClientForAsync(TestUsers.BranchManager);

        var models = await (await rdManager.GetAsync("/api/v1/intelligence/models"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(2, models.GetArrayLength());

        var unitEcon = await (await rdManager.GetAsync("/api/v1/intelligence/finance/unit-economics"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(unitEcon.GetArrayLength() >= 1);
        var r01 = unitEcon.EnumerateArray().First(r => r.GetProperty("recipeCode").GetString() == "R01");
        var firstRecipeId = r01.GetProperty("recipeId").GetInt64();
        Assert.True(r01.GetProperty("unitCogsVnd").GetDecimal() > 0);
        Assert.True(r01.GetProperty("bomBreakdown").GetArrayLength() > 0);

        var sensory = await (await rdManager.PostAsJsonAsync("/api/v1/intelligence/sensory/analyze", new
        {
            recipeId = firstRecipeId,
            waterTempC = 99.0,
            milkSteamTempC = 72.0,
        })).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("BrewForge-SensoryTwin-v2.0", sensory.GetProperty("modelName").GetString());
        Assert.True(sensory.GetProperty("axes").GetProperty("overallHarmony").GetDouble() > 0);
        Assert.True(sensory.GetProperty("diagnostics").GetArrayLength() > 0);

        var overview = await (await branchManager.GetAsync("/api/v1/intelligence/finance/overview?days=30"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("BrewForge-FinOpt-v2.1", overview.GetProperty("modelName").GetString());
        Assert.Equal(1, overview.GetProperty("branches").GetArrayLength()); // scoped to BranchManager B01

        var opt = await (await rdManager.PostAsJsonAsync("/api/v1/intelligence/finance/optimize", new
        {
            priceChangePct = 4.0,
            wasteReductionTargetPct = 45.0,
            batchPrepFrequency = 4,
            marketingDemandLiftPct = 12.0,
        })).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(opt.GetProperty("forecastComparison").GetArrayLength() == 30);
        Assert.True(opt.GetProperty("batchPrepPlan").GetArrayLength() > 0);
        Assert.True(opt.GetProperty("recommendations").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Finance_overview_uses_the_model_server_and_forecasts_net_cashflow_by_accounting()
    {
        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);
        factory.Forecast.SpoilagePct = 5.0;
        factory.Forecast.SpoilageAsked.Clear();
        try
        {
            var overview = await (await rdManager.GetAsync("/api/v1/intelligence/finance/overview?days=30"))
                .ShouldBeAsync(HttpStatusCode.OK);

            Assert.EndsWith("+ Model API test", overview.GetProperty("modelName").GetString(), StringComparison.Ordinal);
            Assert.NotEmpty(factory.Forecast.SpoilageAsked);
            var waste = overview.GetProperty("spoilageWasteCostVnd").GetDecimal();
            var cogs = overview.GetProperty("totalCogsVnd").GetDecimal();
            Assert.InRange(waste / cogs, 0.0499m, 0.0501m);

            foreach (var point in overview.GetProperty("timeline").EnumerateArray())
            {
                decimal Of(string name) => point.GetProperty(name).GetDecimal();
                Assert.Equal(
                    Of("cashInflowVnd") - Of("cogsOutflowVnd") - Of("wasteOutflowVnd") - Of("operatingOutflowVnd"),
                    Of("netCashflowVnd"));
            }
        }
        finally
        {
            factory.Forecast.SpoilagePct = null;
        }
    }

    [Fact]
    public async Task Finance_forecast_takes_its_weekend_shape_from_the_demand_model_and_says_so()
    {
        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);
        factory.Forecast.SpoilagePct = 5.0;
        factory.Forecast.Cups = (100, 120);
        try
        {
            var overview = await (await rdManager.GetAsync("/api/v1/intelligence/finance/overview?days=30"))
                .ShouldBeAsync(HttpStatusCode.OK);

            var sources = overview.GetProperty("sources");
            Assert.Equal("CONNECTED", sources.GetProperty("status").GetString());
            Assert.True(sources.GetProperty("demandForecastFromModel").GetBoolean());
            Assert.Equal(20.0, sources.GetProperty("weekendDemandLiftPct").GetDouble());
            Assert.Equal(sources.GetProperty("spoilagePairsAsked").GetInt32(),
                sources.GetProperty("spoilagePairsPredicted").GetInt32());

            // The same number every weekday and every weekend day: the built-in growth trend is gone.
            var forecast = overview.GetProperty("timeline").EnumerateArray()
                .Where(p => p.GetProperty("isForecast").GetBoolean())
                .ToLookup(
                    p => DateOnly.ParseExact(p.GetProperty("date").GetString()!, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
                    p => p.GetProperty("cupsSold").GetInt32());
            var weekend = Assert.Single(forecast[true].Distinct());
            var weekday = Assert.Single(forecast[false].Distinct());
            Assert.True(weekend >= weekday);

            var simulation = await (await rdManager.PostAsJsonAsync("/api/v1/intelligence/finance/optimize",
                new { priceChangePct = 0, wasteReductionTargetPct = 0 })).ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal(overview.GetProperty("spoilageRatePct").GetDouble(),
                simulation.GetProperty("baselineSpoilagePct").GetDouble());

            var server = await (await rdManager.GetAsync("/api/v1/intelligence/model-server"))
                .ShouldBeAsync(HttpStatusCode.OK);
            Assert.Equal("CONNECTED", server.GetProperty("status").GetString());
            Assert.Equal(2, server.GetProperty("metrics").GetArrayLength());
        }
        finally
        {
            factory.Forecast.SpoilagePct = null;
            factory.Forecast.Cups = null;
        }
    }

    [Fact]
    public async Task Without_a_model_server_the_overview_says_its_figures_are_estimates()
    {
        using var rdManager = await factory.ClientForAsync(TestUsers.RdManager);

        var overview = await (await rdManager.GetAsync("/api/v1/intelligence/finance/overview?days=30"))
            .ShouldBeAsync(HttpStatusCode.OK);
        var sources = overview.GetProperty("sources");
        Assert.Equal("NOT_CONFIGURED", sources.GetProperty("status").GetString());
        Assert.False(sources.GetProperty("demandForecastFromModel").GetBoolean());
        Assert.Equal(0, sources.GetProperty("spoilagePairsPredicted").GetInt32());

        var server = await (await rdManager.GetAsync("/api/v1/intelligence/model-server"))
            .ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("NOT_CONFIGURED", server.GetProperty("status").GetString());
    }
}
