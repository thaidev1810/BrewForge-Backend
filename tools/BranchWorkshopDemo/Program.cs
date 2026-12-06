using BrewForge.Domain.Common; using System.Net; using System.Net.Http.Json; using System.Text.Json;
using BrewForge.Api.Tests.Infrastructure; using Microsoft.EntityFrameworkCore; using Microsoft.Extensions.DependencyInjection; using BrewForge.Infrastructure.Persistence;
using static BrewForge.Api.Tests.Infrastructure.TrainingScenario;
// Test-only demo host: the factory creates an owned UUID database on loopback.
// No shared startup, seed, external provider or API5113 configuration is used.
var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "backend", "BrewForge.slnx")))
    root = Directory.GetParent(root)?.FullName ?? throw new InvalidOperationException("Run within the BrewForge repository.");
var artifacts = Environment.GetEnvironmentVariable("BREWFORGE_DEMO_ARTIFACTS")
    ?? Path.Combine(Directory.GetParent(root)!.FullName, "BrewForge-task-artifacts");
Directory.CreateDirectory(artifacts);
Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_BREWFORGE_API", Path.Combine(root,"backend","src","BrewForge.Api"));
var apiPort=int.TryParse(Environment.GetEnvironmentVariable("BREWFORGE_UI_API_PORT"),out var requestedApi)?requestedApi:5115;
var frontendPort=int.TryParse(Environment.GetEnvironmentVariable("BREWFORGE_UI_FE_PORT"),out var requestedFe)?requestedFe:5177;
if(apiPort==5113 || apiPort is <1024 or >65535 || frontendPort is <1024 or >65535)throw new InvalidOperationException("Invalid owned UI test ports");
var factory=new BrewForgeApiFactory();if(args.Contains("prepare-only"))factory.RetainStandaloneEvidence();else factory.EnableBrowserHost(apiPort,frontendPort);
if(Environment.GetEnvironmentVariable("PilotDemo__Enabled")=="true")factory.EnablePilotDemo();
if(args.Contains("owned-real-push"))factory.EnableOwnedRealPush();
if(args.Contains("resume")) {
 var retained=JsonDocument.Parse(File.ReadAllText(Path.Combine(artifacts,"demo-manifest.json"))).RootElement;
 var storage=Path.GetFullPath(retained.GetProperty("storage").GetString()!);
 if(!Path.GetDirectoryName(storage)!.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()),StringComparison.OrdinalIgnoreCase) || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(storage),"^brewforge-test-videos-[a-f0-9]{32}$")) throw new InvalidOperationException("Not owned test storage");
 Directory.CreateDirectory(storage);
 factory.AttachRetainedBrowserDatabase(retained.GetProperty("database").GetString()!,storage);
 try { await factory.InitializeAsync(); } catch(InvalidOperationException e) when(e.Message.StartsWith("Retained test database is not ready")) {
  await using var scope=factory.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
 }
 if(args.Contains("prepare-pilot10")) {
  var pilotStem=args.FirstOrDefault(a=>a.StartsWith("pilot-run="))?.Split('=')[1]??"pilot10";
  if(!System.Text.RegularExpressions.Regex.IsMatch(pilotStem,"^pilot10[a-z0-9-]*$"))throw new InvalidOperationException("Invalid pilot run name");
  var path=Path.Combine(artifacts,pilotStem+"-fixture.json");
  if(!File.Exists(path)) {
   var allocatedPath=Path.Combine(artifacts,pilotStem+"-allocated.json");
   long newRecipe,newVersion,publishedId;
   if(File.Exists(allocatedPath)){var allocated=JsonDocument.Parse(File.ReadAllText(allocatedPath)).RootElement;newRecipe=allocated.GetProperty("recipeId").GetInt64();newVersion=allocated.GetProperty("versionId").GetInt64();publishedId=allocated.GetProperty("courseId").GetInt64();}
   else{(newRecipe,newVersion)=await factory.NewReleasedRecipeAsync();var published=await factory.NewPublishedCourseAsync(newVersion);publishedId=published.Id();File.WriteAllText(allocatedPath,JsonSerializer.Serialize(new{recipeId=newRecipe,versionId=newVersion,courseId=publishedId}));}
   foreach(var name in new[]{TestUsers.Trainee,"trainee3"}){var staffId=await factory.UserIdAsync(name);if(!await factory.WithDbAsync(db=>db.Certificates.AnyAsync(c=>c.UserId==staffId&&c.RecipeVersionId==newVersion)))await factory.CertifyAsync(staffId,publishedId,newVersion);}
   var inputs=await factory.WithDbAsync(async db=>new {
    Recipe=await db.Recipes.Where(r=>r.Id==newRecipe).Select(r=>new{r.Id,r.RecipeCode,r.Name}).SingleAsync(),
    Ingredients=await db.RecipeVersions.Where(v=>v.Id==newVersion).SelectMany(v=>v.Steps).SelectMany(s=>s.Ingredients).Select(i=>i.IngredientId).Distinct().Join(db.Ingredients,i=>i,x=>x.Id,(i,x)=>new{x.Id,x.Unit}).ToListAsync(),
    Equipment=await db.RecipeVersions.Where(v=>v.Id==newVersion).SelectMany(v=>v.Steps).Select(s=>s.EquipmentClass).Distinct().ToListAsync()
   });
   foreach(var branch in new[]{TestUsers.BranchManager,"branchmgr2"}) {
    using var bm=await factory.ClientForAsync(branch);
    foreach(var i in inputs.Ingredients)await(await bm.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=i.Id,lotCode="P10-"+newRecipe+"-"+i.Id,expiresOn=Today.AddDays(14),receivedOn=Today,location="COUNTER",quantity=5000m,unit=i.Unit.Code(),commandKey="p10-"+newRecipe+"-"+i.Id})).ShouldBeAsync(HttpStatusCode.OK);
    var assetState=await(await bm.GetAsync("/api/v1/branch-inventory")).Content.ReadFromJsonAsync<JsonElement>();
    foreach(var e in inputs.Equipment.Where(e=>!string.IsNullOrWhiteSpace(e)))if(!assetState.GetProperty("assets").EnumerateArray().Any(a=>a.GetProperty("equipmentClass").GetString()==e&&a.GetProperty("status").GetString()=="WORKING"))await(await bm.PostAsJsonAsync("/api/v1/branch-inventory/assets",new{equipmentClass=e,assetCode="P10-"+branch+"-"+newRecipe+"-"+e,location="Pilot demo"})).ShouldBeAsync(HttpStatusCode.OK);
   }
   File.WriteAllText(path,JsonSerializer.Serialize(new{runId="PILOT10_"+DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmss"),database=factory.TestDatabaseName,recipeId=newRecipe,versionId=newVersion,courseId=publishedId,branchA=await factory.BranchIdAsync("B01"),branchB=await factory.BranchIdAsync("B02"),inputs}));
  }
  Console.WriteLine("PILOT10_PREREQUISITES_READY");
 }
 if(args.Contains("prepare-branch-b")) {
  // Explicit historical prerequisites for the new UI acceptance graph only. The strict retained
  // UUID/storage guards above run before this; never invoked by a normal resume.
  var drinkData=retained.GetProperty("drink");var retainedCourseId=drinkData.GetProperty("CourseId").GetInt64();
  var versionId=drinkData.GetProperty("VersionId").GetInt64();
  if(!await factory.WithDbAsync(db=>db.Certificates.AnyAsync(c=>c.RecipeVersionId==versionId&&c.UserId==db.Users.Where(u=>u.Username=="trainee3").Select(u=>u.Id).First())))
   await factory.CertifyAsync(await factory.UserIdAsync("trainee3"),retainedCourseId,versionId);
  var branchB=await factory.BranchIdAsync("B02");
  if(!await factory.WithDbAsync(db=>db.BranchLaunchStatuses.AnyAsync(l=>l.BranchId==branchB&&l.RecipeId==drinkData.GetProperty("RecipeId").GetInt64())))
   await factory.GoLiveAsync("B02",drinkData.GetProperty("RecipeId").GetInt64(),versionId,liveDaysAgo:10);
  Console.WriteLine("PREPARED_BRANCH_B_HISTORICAL_FIXTURE");
 }
 if(args.Contains("certify-main-trainer")) {
  var main=JsonDocument.Parse(File.ReadAllText(Path.Combine(artifacts,"main-flow.json"))).RootElement;
  var mainCourseId=main.GetProperty("courseId").GetInt64();var mainVersionId=main.GetProperty("versionId").GetInt64();
  if(!await factory.WithDbAsync(db=>db.Courses.AnyAsync(c=>c.Id==mainCourseId&&c.RecipeVersionId==mainVersionId&&c.Title.StartsWith("UI_ACCEPTANCE_"))))throw new InvalidOperationException("Not owned acceptance course");
  var mainTrainer=await factory.UserIdAsync(TestUsers.Trainer);
  if(!await factory.WithDbAsync(db=>db.Certificates.AnyAsync(c=>c.UserId==mainTrainer&&c.RecipeVersionId==mainVersionId)))await factory.CertifyAsync(mainTrainer,mainCourseId,mainVersionId);
  Console.WriteLine("PREPARED_HISTORICAL_MAIN_TRAINER_CERTIFICATE");
 }
 if(args.Contains("send-owned-push")) {
  if(!args.Contains("prepare-only")||!args.Contains("owned-real-push"))throw new InvalidOperationException("Explicit standalone real-push mode required");
  var ownedId=long.Parse(args.Single(a=>a.StartsWith("push-user=")).Split('=')[1]);
  var ownedName=await factory.WithDbAsync(db=>db.Users.Where(u=>u.Id==ownedId).Select(u=>u.Username).SingleAsync());
  if(!ownedName.StartsWith("i54push"))throw new InvalidOperationException("Not an owned push identity");
  var target=await factory.WithDbAsync(db=>db.PushSubscriptions.Where(s=>s.UserId==ownedId).Select(s=>new BrewForge.Application.Abstractions.PushTarget(s.Endpoint,s.P256dh,s.Auth)).SingleAsync());
  await using var ownedScope=factory.Services.CreateAsyncScope();
  var sender=ownedScope.ServiceProvider.GetRequiredService<BrewForge.Application.Abstractions.IPushSender>();
  var sent=await sender.SendAsync(target,JsonSerializer.Serialize(new{title="INVENTORY54_PUSH",body="Synthetic notification for the owned test browser only",data=new{url="/barista/notifications"}}),CancellationToken.None);
  File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("BREWFORGE_PUSH_EVIDENCE_DIR") ?? Path.Combine(Directory.GetParent(root)!.FullName,"BrewForge-task-artifacts","inventory-completion-20261126"),"N03-send-result.json"),JsonSerializer.Serialize(new{userId=ownedId,result=sent.ToString(),providerAccepted=sent==BrewForge.Application.Abstractions.PushResult.Delivered,sentAt=DateTimeOffset.UtcNow}));
 }
 Console.WriteLine("RESUMED_READY "+factory.TestDatabaseName); if(!args.Contains("prepare-only")) await Task.Delay(Timeout.Infinite); return;
}
await factory.InitializeAsync();
var drink=await factory.NewTaughtDrinkAsync(1,180m,"ml");
using var manager=await factory.ClientForAsync(TestUsers.BranchManager);
long water=0;string equipment="";
await factory.WithDbAsync(async db=>{water=await db.Ingredients.Where(i=>i.IngredientCode=="ING-WATER").Select(i=>i.Id).SingleAsync();equipment=await db.StandardEquipment.Where(e=>e.Id==drink.EquipmentId).Select(e=>e.EquipmentClass).SingleAsync();});
await (await manager.PostAsJsonAsync("/api/v1/branch-inventory/assets",new{equipmentClass=equipment,assetCode="DEMO-MACHINE-1",location="Quầy"})).ShouldBeAsync(HttpStatusCode.OK);
await (await manager.PostAsJsonAsync("/api/v1/branch-inventory/assets",new{equipmentClass=equipment,assetCode="DEMO-MACHINE-2",location="Quầy"})).ShouldBeAsync(HttpStatusCode.OK);
await (await manager.PostAsJsonAsync("/api/v1/branch-inventory/lots",new{ingredientId=water,lotCode="DEMO-WATER",expiresOn=Today.AddDays(10),receivedOn=Today,location="COUNTER",quantity=20000m,unit="ml",commandKey="demo-water"})).ShouldBeAsync(HttpStatusCode.OK);
using var trainer=await factory.ClientForAsync(TestUsers.Trainer);using var rd=await factory.ClientForAsync(TestUsers.RdManager);
var course=await factory.NewCourseAsync();var courseId=course.Id();var version=course.GetProperty("recipeVersionId").GetInt64();
// Browser authors two workshop definitions before publication and schedules the first learning cycle.
File.WriteAllText(Path.Combine(artifacts,"demo-manifest.json"),JsonSerializer.Serialize(new{runId=Environment.GetEnvironmentVariable("BREWFORGE_UI_RUN_ID")??"BRANCH_WORKSHOP_20261126",database=factory.TestDatabaseName,api="http://localhost:"+apiPort,frontend="http://localhost:"+frontendPort,schema=29,drink,water,equipment,workshopCourseId=courseId,workshopVersionId=version,storage=factory.VideoRoot}));
Console.WriteLine("DEMO_READY "+factory.TestDatabaseName);
var signal=Path.Combine(artifacts,"prepare-workshop.signal");
while(true) {
 if(File.Exists(signal)) {
  File.Delete(signal);
  try {
   await factory.CompleteAuthoringAsync(courseId);
   await (await trainer.PostAsync($"/api/v1/courses/{courseId}/submit",null)).ShouldBeAsync(HttpStatusCode.OK);
   await (await rd.PostAsync($"/api/v1/courses/{courseId}/approve",null)).ShouldBeAsync(HttpStatusCode.OK);
   var trainerId=await factory.UserIdAsync(TestUsers.Trainer);
   await factory.CertifyAsync(trainerId,courseId,version);
   // Product certification alone does not qualify someone to teach this SOP.
   // Create the actual PERFORMANCE and TEACHING qualification through the
   // supported API workflow before the browser cases assign this trainer.
   await factory.QualifyWorkshopTrainerAsync(trainerId,courseId);
   var branch=await factory.BranchIdAsync("B01");
   using var tm=await factory.ClientForAsync(TestUsers.TrainingManager);
   await (await tm.PostAsync($"/api/v1/workshops/teaching-scope/{await factory.UserIdAsync(TestUsers.Trainer)}/{branch}",null)).ShouldBeAsync(HttpStatusCode.NoContent);
   var assignment=await (await trainer.PostAsJsonAsync("/api/v1/assignments",new{courseId,branchId=branch,employeeIds=new[]{await factory.UserIdAsync("trainee"),await factory.UserIdAsync("trainee2")},allTrainees=false,deadline=Today.AddDays(10),reason="Browser workshop demo"})).ShouldBeAsync(HttpStatusCode.Created);
   File.WriteAllText(Path.Combine(artifacts,"workshop-prepared.json"),assignment.GetRawText());
   Console.WriteLine("WORKSHOP_PREPARED");
  }catch(Exception e){Console.WriteLine("PREP_ERROR "+e.Message);}
 }
 await Task.Delay(500);
}
