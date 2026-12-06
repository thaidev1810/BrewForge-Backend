using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure;
using static BrewForge.Api.Tests.Infrastructure.TrainingScenario;
namespace BrewForge.Api.Tests.Slice7;
[Collection(ApiCollection.Name)]
public sealed class WorkshopApiTests(BrewForgeApiFactory factory)
{
    private const string Root = "/api/v1/workshops";
    [Fact]
    public async Task Unscheduled_draft_can_be_cancelled_without_inventing_times_or_reopening_it()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var manager = await factory.ClientForAsync(TestUsers.BranchManager);
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        var courseId = (await factory.NewCourseAsync()).Id();
        var requirement = await (await trainer.PostAsJsonAsync($"{Root}/courses/{courseId}/requirements", new
        {
            name = "Cancel an unscheduled draft", skill = "Dose", durationMinutes = 30,
            mandatory = true, passCriteria = "Dose correctly", criticalSkills = new[] { "Dose" },
        })).ShouldBeAsync(HttpStatusCode.OK);
        var created = await (await manager.PostAsJsonAsync(Root, new
        {
            requirementId = requirement.Id(), branchId = await factory.BranchIdAsync("B01"),
            timeZone = "Asia/Ho_Chi_Minh", room = "", address = "", capacity = 12, draft = true,
        })).ShouldBeAsync(HttpStatusCode.OK);
        var id = created.Id();
        await (await manager.PostAsJsonAsync($"{Root}/{id}/cancel", new { accept = false, reason = "Draft no longer required" }))
            .ShouldBeAsync(HttpStatusCode.NoContent);
        var list = await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
        var saved = list.EnumerateArray().Single(w => w.GetProperty("session").Id() == id);
        Assert.Equal("CANCELLED", saved.GetProperty("session").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("session").GetProperty("startsAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("session").GetProperty("endsAt").ValueKind);
        Assert.Empty(saved.GetProperty("participants").EnumerateArray());
        await (await tm.PostAsJsonAsync($"{Root}/{id}/assign", new { trainerId = await factory.UserIdAsync(TestUsers.Trainer) }))
            .ShouldBeAsync(HttpStatusCode.Conflict);
        await (await manager.PutAsJsonAsync($"{Root}/{id}", new
        {
            requirementId = requirement.Id(), branchId = await factory.BranchIdAsync("B01"),
            timeZone = "Asia/Ho_Chi_Minh", room = "", address = "", capacity = 12, draft = true,
        })).ShouldBeAsync(HttpStatusCode.Conflict);
    }
    [Fact]
    public async Task W05_Pending_excused_cancelled_wrong_program_capacity_and_trainer_conflicts_stay_distinct()
    {
        using var trainer=await factory.ClientForAsync(TestUsers.Trainer);
        using var manager=await factory.ClientForAsync(TestUsers.BranchManager);
        using var tm=await factory.ClientForAsync(TestUsers.TrainingManager);
        using var rd=await factory.ClientForAsync(TestUsers.RdManager);
        var course=await factory.NewCourseAsync();var courseId=course.Id();
        var requirement=(await (await trainer.PostAsJsonAsync($"{Root}/courses/{courseId}/requirements",new{name="W05 mandatory",skill="Dose",durationMinutes=30,mandatory=true,passCriteria="Dose",criticalSkills=new[]{"Dose"}})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await factory.CompleteAuthoringAsync(courseId);
        await (await trainer.PostAsync($"/api/v1/courses/{courseId}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/courses/{courseId}/approve",null)).ShouldBeAsync(HttpStatusCode.OK);
        var branch=await factory.BranchIdAsync("B01");var trainerId=await factory.UserIdAsync(TestUsers.Trainer);
        var assignment=await (await trainer.PostAsJsonAsync("/api/v1/assignments",new{courseId,branchId=branch,employeeIds=new[]{await factory.UserIdAsync("trainee"),await factory.UserIdAsync("trainee2")},allTrainees=false,deadline=Today.AddDays(10),reason="W05 negative cases"})).ShouldBeAsync(HttpStatusCode.Created);
        var ids=assignment.GetProperty("enrollmentIds").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        var start=DateTimeOffset.UtcNow.AddDays(-5);
        async Task<long> Session(long req,string room)=> (await (await manager.PostAsJsonAsync(Root,new{requirementId=req,branchId=branch,startsAt=start,endsAt=start.AddMinutes(30),timeZone="Asia/Ho_Chi_Minh",room,address="Test A",capacity=1,draft=false})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        var session=await Session(requirement,"W05-"+courseId);
        await (await manager.PostAsJsonAsync($"{Root}/{session}/participants",new{enrollmentIds=ids})).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await manager.PostAsJsonAsync($"{Root}/{session}/participants",new{enrollmentIds=new[]{ids[0]}})).ShouldBeAsync(HttpStatusCode.NoContent);
        var pending=await (await trainer.GetAsync($"{Root}/enrollments/{ids[0]}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(pending.GetProperty("eligible").GetBoolean());Assert.Contains("Chờ giảng viên xác nhận",pending.ToString());
        await (await tm.PostAsync($"{Root}/teaching-scope/{trainerId}/{branch}",null)).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await tm.PostAsJsonAsync($"{Root}/{session}/assign",new{trainerId})).ShouldBeAsync(HttpStatusCode.Conflict);
        await factory.QualifyWorkshopTrainerAsync(trainerId,courseId);
        await (await tm.PostAsJsonAsync($"{Root}/{session}/assign",new{trainerId})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await trainer.PostAsJsonAsync($"{Root}/{session}/reply",new{accept=true,reason="Observed workshop"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var overlap=await Session(requirement,"W05-other-room-"+courseId);
        await (await manager.PostAsJsonAsync($"{Root}/{overlap}/participants",new{enrollmentIds=new[]{ids[0]}})).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await tm.PostAsJsonAsync($"{Root}/{overlap}/assign",new{trainerId})).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await trainer.PutAsJsonAsync($"{Root}/{session}/participants/{ids[0]}",new{attendance="EXCUSED",skills=new Dictionary<string,bool>{{"Dose",true}},reason="Approved leave"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var excused=await (await trainer.GetAsync($"{Root}/enrollments/{ids[0]}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(excused.GetProperty("eligible").GetBoolean());Assert.Contains("Cần học bù",excused.ToString());
        await (await manager.PostAsJsonAsync($"{Root}/{session}/cancel",new{reason="Machine broken; branch cancels workshop"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var cancelled=await (await trainer.GetAsync($"{Root}/enrollments/{ids[0]}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(cancelled.GetProperty("eligible").GetBoolean());Assert.Contains("không tính vắng",cancelled.ToString());
        await (await trainer.PutAsJsonAsync($"{Root}/{session}/participants/{ids[0]}",new{attendance="PRESENT",skills=new Dictionary<string,bool>{{"Dose",true}},reason="Cancelled session must not qualify"})).ShouldBeAsync(HttpStatusCode.Conflict);
        var otherCourse=await factory.NewCourseAsync();
        Assert.NotEqual(course.GetProperty("recipeVersionId").GetInt64(),otherCourse.GetProperty("recipeVersionId").GetInt64());
        var otherReq=(await (await trainer.PostAsJsonAsync($"{Root}/courses/{otherCourse.Id()}/requirements",new{name="Other SOP makeup",skill="Dose",durationMinutes=30,mandatory=true,passCriteria="Dose",criticalSkills=new[]{"Dose"}})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await factory.CompleteAuthoringAsync(otherCourse.Id());
        await (await trainer.PostAsync($"/api/v1/courses/{otherCourse.Id()}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/courses/{otherCourse.Id()}/approve",null)).ShouldBeAsync(HttpStatusCode.OK);
        var otherSession=await Session(otherReq,"W05-wrong-SOP-"+courseId);
        await (await manager.PostAsJsonAsync($"{Root}/{otherSession}/participants",new{enrollmentIds=new[]{ids[0]}})).ShouldBeAsync(HttpStatusCode.Conflict);
    }
    [Fact]
    public async Task Explicit_teaching_scope_allows_cross_branch_roster_marks_and_usage_without_moving_account()
    {
        using var author=await factory.ClientForAsync(TestUsers.Trainer);
        using var trainer=await factory.ClientForAsync("trainer1");
        using var tm=await factory.ClientForAsync(TestUsers.TrainingManager);
        using var manager=await factory.ClientForAsync(TestUsers.BranchManagerB02);
        using var rd=await factory.ClientForAsync(TestUsers.RdManager);
        using var admin=await factory.ClientForAsync(TestUsers.Admin);
        var course=await factory.NewCourseAsync();var courseId=course.Id();
        var requirement=(await (await author.PostAsJsonAsync($"{Root}/courses/{courseId}/requirements",new{name="Scoped practice",skill="Dose",durationMinutes=60,mandatory=true,passCriteria="Dose passed",criticalSkills=new[]{"Dose"}})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await factory.CompleteAuthoringAsync(courseId);
        await (await author.PostAsync($"/api/v1/courses/{courseId}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/courses/{courseId}/approve",null)).ShouldBeAsync(HttpStatusCode.OK);
        var trainerId=await factory.UserIdAsync("trainer1");var originalBranch=await factory.BranchIdAsync("B01");var branch=await factory.BranchIdAsync("B02");
        await factory.QualifyWorkshopTrainerAsync(trainerId,courseId);
        var assignment=await (await author.PostAsJsonAsync("/api/v1/assignments",new{courseId,branchId=branch,employeeIds=new[]{await factory.UserIdAsync("trainee3")},allTrainees=false,deadline=Today.AddDays(10),reason="Cross branch teaching test"})).ShouldBeAsync(HttpStatusCode.Created);
        var enrollment=assignment.GetProperty("enrollmentIds")[0].GetInt64();var start=DateTimeOffset.UtcNow.AddDays(-3);
        var session=(await (await manager.PostAsJsonAsync(Root,new{requirementId=requirement,branchId=branch,startsAt=start,endsAt=start.AddHours(1),timeZone="Asia/Ho_Chi_Minh",room="SCOPE-"+courseId,address="Branch B",capacity=1,draft=false})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await (await manager.PostAsJsonAsync($"{Root}/{session}/participants",new{enrollmentIds=new[]{enrollment}})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await tm.PostAsJsonAsync($"{Root}/{session}/assign",new{trainerId})).ShouldBeAsync(HttpStatusCode.Conflict);
        await (await tm.PostAsync($"{Root}/teaching-scope/{trainerId}/{branch}",null)).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await tm.PostAsJsonAsync($"{Root}/{session}/assign",new{trainerId})).ShouldBeAsync(HttpStatusCode.NoContent);
        var own=(await (await trainer.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK)).EnumerateArray();
        Assert.Contains(own,w=>w.GetProperty("session").Id()==session);
        await (await trainer.PostAsJsonAsync($"{Root}/{session}/reply",new{accept=true,reason="Explicit scope accepted"})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await trainer.PutAsJsonAsync($"{Root}/{session}/participants/{enrollment}",new{attendance="PRESENT",skills=new Dictionary<string,bool>{{"Dose",true}},reason="Scoped observation"})).ShouldBeAsync(HttpStatusCode.NoContent);
        Assert.True((await (await trainer.GetAsync($"{Root}/enrollments/{enrollment}/gate")).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("eligible").GetBoolean());
        var ingredient=(await (await admin.PostAsJsonAsync("/api/v1/ingredients",new{ingredientCode="SC-"+Guid.NewGuid().ToString("N")[..8],name="Scoped material",unit="ml",shelfLifeHours=24})).ShouldBeAsync(HttpStatusCode.Created)).Id();
        var lot=(await (await manager.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=ingredient,quantity=1000m,unit="ml",location="COUNTER",lotCode="SCOPE-"+courseId,receivedOn=Today,expiresOn=Today.AddDays(5),commandKey=Guid.NewGuid().ToString("N")})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        foreach(var quantity in new[]{200m,150m})await (await trainer.PutAsJsonAsync($"{Root}/{session}/usage",new{ingredientId=ingredient,quantity,reason="Scoped actual usage"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var inventory=await (await manager.GetAsync("/api/v1/branch-inventory")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(850m,inventory.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==lot).GetProperty("lot").GetProperty("quantity").GetDecimal());
        var stillBranch=await factory.WithDbAsync(db=>Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Users.Where(u=>u.Id==trainerId).Select(u=>u.BranchId)));
        Assert.Equal(originalBranch,stillBranch);
    }
    [Fact]
    public async Task W01_W04_Roster_assignment_decline_attendance_makeup_and_exam_gate()
    {
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);
        using var manager = await factory.ClientForAsync(TestUsers.BranchManager);
        using var tm = await factory.ClientForAsync(TestUsers.TrainingManager);
        using var rd = await factory.ClientForAsync(TestUsers.RdManager);
        var course = await factory.NewCourseAsync(); var courseId = course.Id();
        var requirements = new List<long>();
        for(var i=1;i<=2;i++) requirements.Add((await (await trainer.PostAsJsonAsync($"{Root}/courses/{courseId}/requirements",new {
            name=$"Workshop {i}",skill="Clean technique",durationMinutes=30,mandatory=true,passCriteria="Every critical skill",criticalSkills=new[]{"Clean","Dose"}
        })).ShouldBeAsync(HttpStatusCode.OK)).Id());
        // Author hands scheduling to the right branch while the course is still a draft.
        await (await trainer.PostAsJsonAsync($"{Root}/courses/{courseId}/request-scheduling",new{branchId=await factory.BranchIdAsync("B01"),reason="First cohort"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var available=await (await manager.GetAsync(Root+"/courses")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Contains(available.EnumerateArray(),c=>c.Id()==courseId&&c.GetProperty("state").GetString()=="DRAFT");
        var draft=(await (await manager.PostAsJsonAsync(Root,new{requirementId=requirements[0],branchId=await factory.BranchIdAsync("B01"),startsAt=(DateTimeOffset?)null,endsAt=(DateTimeOffset?)null,timeZone="Asia/Ho_Chi_Minh",room="",address="",capacity=2,draft=true})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await (await tm.PostAsJsonAsync($"{Root}/{draft}/assign",new{trainerId=await factory.UserIdAsync(TestUsers.Trainer)})).ShouldBeAsync(HttpStatusCode.Conflict);
        await factory.CompleteAuthoringAsync(courseId);
        await (await trainer.PostAsync($"/api/v1/courses/{courseId}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
        await (await rd.PostAsync($"/api/v1/courses/{courseId}/approve",null)).ShouldBeAsync(HttpStatusCode.OK);
        var branch = await factory.BranchIdAsync("B01");
        var trainerId = await factory.UserIdAsync(TestUsers.Trainer);
        await factory.QualifyWorkshopTrainerAsync(trainerId,courseId);
        await (await tm.PostAsync($"{Root}/teaching-scope/{trainerId}/{branch}",null)).ShouldBeAsync(HttpStatusCode.NoContent);
        var assignment=await (await trainer.PostAsJsonAsync("/api/v1/assignments",new {courseId,branchId=branch,employeeIds=new[]{await factory.UserIdAsync("trainee"),await factory.UserIdAsync("trainee2")},allTrainees=false,deadline=Today.AddDays(10),reason="Workshop test"})).ShouldBeAsync(HttpStatusCode.Created);
        var ids=assignment.GetProperty("enrollmentIds").EnumerateArray().Select(x=>x.GetInt64()).ToArray(); Assert.Equal(2,ids.Length);
        var first=ids[0]; var second=ids[1];
        var sessions = new List<long>();
        for(var i=0;i<2;i++)
        {
            var start=DateTimeOffset.UtcNow.AddDays(-2).AddHours(i*2).ToOffset(TimeSpan.FromHours(7));
            var session=await (await manager.PostAsJsonAsync(Root,new {requirementId=requirements[i],branchId=branch,startsAt=start,endsAt=start.AddMinutes(30),timeZone="Asia/Ho_Chi_Minh",room="Workshop "+courseId,address="Test branch 1",capacity=2,draft=false})).ShouldBeAsync(HttpStatusCode.OK);
            var id=session.Id();sessions.Add(id);
            await (await manager.PostAsJsonAsync($"{Root}/{id}/participants",new {enrollmentIds=ids})).ShouldBeAsync(HttpStatusCode.NoContent);
            await (await manager.PostAsJsonAsync($"{Root}/{id}/participants",new {enrollmentIds=ids})).ShouldBeAsync(HttpStatusCode.NoContent);
            await (await tm.PostAsJsonAsync($"{Root}/{id}/assign",new {trainerId})).ShouldBeAsync(HttpStatusCode.NoContent);
            if(i==0)
            {
                await (await trainer.PostAsJsonAsync($"{Root}/{id}/reply",new {accept=false,reason="Unavailable"})).ShouldBeAsync(HttpStatusCode.NoContent);
                var list=await (await manager.GetAsync(Root)).ShouldBeAsync(HttpStatusCode.OK);
                Assert.Equal(2,list.EnumerateArray().Single(x=>x.GetProperty("session").Id()==id).GetProperty("participants").GetArrayLength());
                await (await tm.PostAsJsonAsync($"{Root}/{id}/assign",new {trainerId})).ShouldBeAsync(HttpStatusCode.NoContent);
            }
            await (await trainer.PostAsJsonAsync($"{Root}/{id}/reply",new {accept=true,reason="Accepted"})).ShouldBeAsync(HttpStatusCode.NoContent);
            foreach(var learner in ids)
                await (await trainer.PutAsJsonAsync($"{Root}/{id}/participants/{learner}",new {attendance=learner==second&&i==1?"ABSENT":"PRESENT",skills=new Dictionary<string,bool>{{"Clean",true},{"Dose",true}},reason="Observed"})).ShouldBeAsync(HttpStatusCode.NoContent);
        }
        var gate1=await (await trainer.GetAsync($"{Root}/enrollments/{first}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.True(gate1.GetProperty("eligible").GetBoolean());
        var gate2=await (await trainer.GetAsync($"{Root}/enrollments/{second}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(gate2.GetProperty("eligible").GetBoolean());
        Assert.Contains("Workshop 2",gate2.ToString());
        await (await trainer.PostAsJsonAsync($"/api/v1/enrollments/{second}/practical-schedules",new {scheduledAt=DateTimeOffset.UtcNow.AddDays(1),location="Exam"})).ShouldBeAsync(HttpStatusCode.Conflict);
        // A separate equivalent session keeps the original absence as history.
        var makeupStart=DateTimeOffset.UtcNow.AddDays(-1).ToOffset(TimeSpan.FromHours(7));
        var makeup=(await (await manager.PostAsJsonAsync(Root,new {requirementId=requirements[1],branchId=branch,startsAt=makeupStart,endsAt=makeupStart.AddMinutes(30),timeZone="Asia/Ho_Chi_Minh",room="Makeup "+courseId,address="Test branch 1",capacity=1,draft=false})).ShouldBeAsync(HttpStatusCode.OK)).Id();
        await (await manager.PostAsJsonAsync($"{Root}/{makeup}/participants",new {enrollmentIds=new[]{second}})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await tm.PostAsJsonAsync($"{Root}/{makeup}/assign",new {trainerId})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await trainer.PostAsJsonAsync($"{Root}/{makeup}/reply",new {accept=true,reason="Makeup"})).ShouldBeAsync(HttpStatusCode.NoContent);
        await (await trainer.PutAsJsonAsync($"{Root}/{makeup}/participants/{second}",new {attendance="PRESENT",skills=new Dictionary<string,bool>{{"Clean",true},{"Dose",true}},reason="Makeup complete"})).ShouldBeAsync(HttpStatusCode.NoContent);
        Assert.True((await (await trainer.GetAsync($"{Root}/enrollments/{second}/gate")).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("eligible").GetBoolean());
        // K06: workshop usage is an absolute total; retry and correction never create POS cups.
        using var admin = await factory.ClientForAsync(TestUsers.Admin);
        var ingredient=(await (await admin.PostAsJsonAsync("/api/v1/ingredients",new{ingredientCode="WK-"+Guid.NewGuid().ToString("N")[..8],name="Workshop milk",unit="ml",shelfLifeHours=24})).ShouldBeAsync(HttpStatusCode.Created)).Id();
        var lotId=(await (await manager.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=ingredient,lotCode="WK-"+courseId,expiresOn=Today.AddDays(5),receivedOn=Today,location="COUNTER",quantity=1000m,unit="ml",commandKey=Guid.NewGuid().ToString("N")})).ShouldBeAsync(HttpStatusCode.OK)).GetInt64();
        var salesBefore=await factory.WithDbAsync(db=>Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.SalesRecords));
        foreach(var quantity in new[]{200m,200m,150m})
            await (await trainer.PutAsJsonAsync($"{Root}/{sessions[0]}/usage",new{ingredientId=ingredient,quantity,reason="Actual usage confirmed"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var stock=await (await manager.GetAsync("/api/v1/branch-inventory")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(850m,stock.GetProperty("lots").EnumerateArray().Single(x=>x.GetProperty("lot").Id()==lotId).GetProperty("lot").GetProperty("quantity").GetDecimal());
        Assert.Equal(salesBefore,await factory.WithDbAsync(db=>Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.SalesRecords)));
        // Skill failure is distinct from presence and never earns the workshop gate.
        await (await trainer.PutAsJsonAsync($"{Root}/{sessions[0]}/participants/{first}",new{attendance="PRESENT",skills=new Dictionary<string,bool>{{"Clean",false},{"Dose",true}},reason="Needs practice"})).ShouldBeAsync(HttpStatusCode.NoContent);
        var skillGate=await (await trainer.GetAsync($"{Root}/enrollments/{first}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(skillGate.GetProperty("eligible").GetBoolean());Assert.Contains("Clean",skillGate.ToString());
        await (await trainer.PutAsJsonAsync($"{Root}/{sessions[0]}/participants/{first}",new{attendance="PRESENT",skills=new Dictionary<string,bool>{{"Clean",true},{"Dose",true}},reason="Rechecked skills"})).ShouldBeAsync(HttpStatusCode.NoContent);
        // Complete a real theory/quiz/practical cycle after the workshop gate, with the existing valid video fixture.
        var setup=new ClassSetup(courseId,course.GetProperty("recipeVersionId").GetInt64(),0,[],course.GetProperty("modules").EnumerateArray().Select(x=>x.Id()).ToArray());
        var firstUser=await factory.WithDbAsync(db=>Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Enrollments.Where(x=>x.Id==first).Select(x=>x.User.Username)));
        await factory.CompleteModulesAsync(firstUser,first,setup.ModuleIds);
        var completedLearner=new EligibleLearner(setup,firstUser,await factory.UserIdAsync(firstUser),first);
        await (await factory.AttemptQuizAsync(completedLearner)).ShouldBeAsync(HttpStatusCode.OK);
        var practical=await (await factory.EvaluatePracticalAsync(completedLearner)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal("PASSED",practical.GetProperty("enrollmentState").GetString());
        Assert.Equal(JsonValueKind.Number,practical.GetProperty("certificateId").ValueKind);
        // Reset creates a fresh learning cycle on the same enrollment id: prior practice cannot qualify it.
        var secondUser=await factory.WithDbAsync(db=>Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Enrollments.Where(x=>x.Id==second).Select(x=>x.User.Username)));
        var retaker=new EligibleLearner(setup,secondUser,await factory.UserIdAsync(secondUser),second);
        await factory.CompleteModulesAsync(secondUser,second,setup.ModuleIds);
        for(var attempt=1;attempt<=3;attempt++)
        {
            var failed=await (await factory.AttemptQuizAsync(retaker,"SOP","TECHNIQUE")).ShouldBeAsync(HttpStatusCode.OK);
            if(attempt<3) await factory.CompleteModulesAsync(secondUser,second,setup.ModuleIds);
            else Assert.Equal("LOCKED",failed.GetProperty("enrollmentState").GetString());
        }
        await (await tm.PostAsync($"/api/v1/enrollments/{second}/reset",null)).ShouldBeAsync(HttpStatusCode.OK);
        var resetGate=await (await trainer.GetAsync($"{Root}/enrollments/{second}/gate")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.False(resetGate.GetProperty("eligible").GetBoolean());
        await (await trainer.PutAsJsonAsync($"{Root}/{makeup}/participants/{second}",new{attendance="PRESENT",skills=new Dictionary<string,bool>{{"Clean",true},{"Dose",true}},reason="Old cycle must be rejected"})).ShouldBeAsync(HttpStatusCode.Conflict);
        Assert.Equal("VALID",(await (await trainer.GetAsync($"/api/v1/certificates/{practical.GetProperty("certificateId").GetInt64()}")).ShouldBeAsync(HttpStatusCode.OK)).GetProperty("status").GetString());
        using var other = await factory.ClientForAsync(TestUsers.BranchManagerB02);
        await (await other.PostAsJsonAsync($"{Root}/{sessions[0]}/participants",new {enrollmentIds=ids})).ShouldBeAsync(HttpStatusCode.NotFound);
    }
}
