using System.Text.Json;
using BrewForge.Application; using BrewForge.Application.Abstractions; using BrewForge.Domain.Identity; using BrewForge.Domain.Inventory;
using BrewForge.Infrastructure; using BrewForge.Infrastructure.Persistence; using BrewForge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore; using Microsoft.Extensions.Configuration; using Microsoft.Extensions.DependencyInjection; using Npgsql;
var root=Directory.GetCurrentDirectory();while(!File.Exists(Path.Combine(root,"backend","BrewForge.slnx")))root=Directory.GetParent(root)?.FullName??throw new InvalidOperationException("Run inside BrewForge");
var artifacts=Environment.GetEnvironmentVariable("BREWFORGE_LEGACY_ARTIFACTS")??Path.Combine(Directory.GetParent(root)!.FullName,"BrewForge-task-artifacts");Directory.CreateDirectory(artifacts);
var apiPort=int.TryParse(Environment.GetEnvironmentVariable("BREWFORGE_LEGACY_API_PORT"),out var configuredApi)?configuredApi:Environment.GetEnvironmentVariable("BREWFORGE_LEGACY_ARTIFACTS") is null?5114:5121;
var frontendPort=int.TryParse(Environment.GetEnvironmentVariable("BREWFORGE_LEGACY_FE_PORT"),out var configuredFe)?configuredFe:Environment.GetEnvironmentVariable("BREWFORGE_LEGACY_ARTIFACTS") is null?5176:5181;
if(!((apiPort==5114&&frontendPort==5176)||(apiPort==5115&&frontendPort==5177)||(apiPort==5121&&frontendPort==5181)))throw new InvalidOperationException("Dedicated legacy test port pair required");
if(args.Contains("resume")){
 var retained=JsonDocument.Parse(File.ReadAllText(Path.Combine(artifacts,"legacy-branch-manifest.json"))).RootElement;
 Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_BREWFORGE_API",Path.Combine(root,"backend","src","BrewForge.Api"));
 var resumed=new BrewForgeApiFactory();resumed.EnableBrowserHost(apiPort,frontendPort);
 resumed.AttachRetainedBrowserDatabase(retained.GetProperty("database").GetString()!,retained.GetProperty("storage").GetString()!);
 try{await resumed.InitializeAsync();}catch(InvalidOperationException e)when(e.Message.StartsWith("Retained test database is not ready")){
  await using var scope=resumed.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
 }
 Console.WriteLine("LEGACY_RESUMED_READY "+resumed.TestDatabaseName);await Task.Delay(Timeout.Infinite);return;
}
var server=new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("BREWFORGE_TEST_DB")??"Host=localhost;Port=5432;Username=brewforge;Password=brewforge");
if(server.Host is not ("localhost" or "127.0.0.1" or "::1"))throw new InvalidOperationException("Loopback test PostgreSQL only");
var database="brewforge_test_"+Guid.NewGuid().ToString("N");server.Database="postgres";
await using(var admin=new NpgsqlConnection(server.ConnectionString)){await admin.OpenAsync();await new NpgsqlCommand($"CREATE DATABASE \"{database}\"",admin).ExecuteNonQueryAsync();}
server.Database=database;
File.WriteAllText(Path.Combine(artifacts,"legacy-allocated.json"),JsonSerializer.Serialize(new{database,createdAt=DateTimeOffset.UtcNow,phase="owned database allocated before schema/seed"}));
var qualityLegacy=args.Contains("quality");
object? qualityData=null;
var oldScripts=DatabaseInitializer.ReadScripts().Where(s=>int.Parse(s.Name[..3])<=(qualityLegacy?19:23)).ToList();
await using(var connection=new NpgsqlConnection(server.ConnectionString)){
 await connection.OpenAsync();foreach(var script in oldScripts)await new NpgsqlCommand(script.Sql,connection).ExecuteNonQueryAsync();
 if(qualityLegacy){foreach(var metadata in DatabaseInitializer.ReadScripts().Where(s=>s.Name.StartsWith("022_")||s.Name.StartsWith("023_")))await new NpgsqlCommand(metadata.Sql,connection).ExecuteNonQueryAsync();} // metadata scaffolding only;020 obligation table still absent, explicitly asserted below
 foreach(var script in oldScripts){await using var cmd=new NpgsqlCommand("INSERT INTO schema_script_log(name,checksum) VALUES(@name,@checksum)",connection);cmd.Parameters.AddWithValue("name",script.Name);cmd.Parameters.AddWithValue("checksum",SystemInfoReader.Checksum(script.Sql));await cmd.ExecuteNonQueryAsync();}
}
var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:BrewForge",server.ConnectionString},{"Seed:Enabled","true"},{"Seed:DefaultPassword",BrewForgeApiFactory.SeedPassword},{"Argon2:MemoryKib","8192"},{"Argon2:Iterations","1"}}).Build();
var services=new ServiceCollection();services.AddSingleton<IConfiguration>(config);services.AddSingleton<ICurrentUser>(new LegacyUser());services.AddLogging();services.AddApplication();services.AddInfrastructure(config);
long enrollmentId,ingredientId,certificateId;int receiptCount;long countId;
await using(var provider=services.BuildServiceProvider()){
 await using var scope=provider.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<DataSeeder>().SeedAsync();var db=scope.ServiceProvider.GetRequiredService<BrewForgeDbContext>();
 var managerId=await db.Users.Where(u=>u.Username=="branchmgr").Select(u=>u.Id).SingleAsync();var branchId=await db.Branches.Where(b=>b.BranchCode=="B01").Select(b=>b.Id).SingleAsync();
 ingredientId=await db.Ingredients.Where(i=>i.Unit==BrewForge.Domain.MasterData.IngredientUnit.Millilitre).Select(i=>i.Id).FirstAsync();
 var today=BrewForge.Domain.Launch.TradingCalendar.DateOf(DateTimeOffset.UtcNow);var count=new StockCount(branchId,ingredientId,500m,today,managerId,DateTimeOffset.UtcNow);db.StockCounts.Add(count);db.StockReceipts.Add(new StockReceipt(branchId,ingredientId,200m,today,managerId,DateTimeOffset.UtcNow));await db.SaveChangesAsync();countId=count.Id;
 enrollmentId=await db.Enrollments.Where(e=>e.User.Username=="trainee"&&db.Courses.Any(c=>c.Id==e.CourseId&&c.CourseType==BrewForge.Domain.Courses.CourseType.Product)).Select(e=>e.Id).FirstAsync();
 certificateId=await db.Certificates.Where(c=>c.UserId==db.Users.Where(u=>u.Username=="trainee").Select(u=>u.Id).First()).Select(c=>c.Id).FirstAsync();receiptCount=await db.StockReceipts.CountAsync();
}
if(qualityLegacy){
 await using var connection=new NpgsqlConnection(server.ConnectionString);await connection.OpenAsync();
 await using var absence=new NpgsqlCommand("SELECT to_regclass('public.retraining_obligation') IS NULL",connection);var pre020ObligationTableAbsent=(bool)(await absence.ExecuteScalarAsync())!;if(!pre020ObligationTableAbsent)throw new InvalidOperationException("Legacy quality rows must be created before020");
 async Task<long> Id(string sql){await using var cmd=new NpgsqlCommand(sql,connection);return Convert.ToInt64(await cmd.ExecuteScalarAsync());}
 var qa=await Id("SELECT id FROM app_user WHERE username='auditor'");var employee=await Id("SELECT id FROM app_user WHERE username='trainee'");var branch=await Id("SELECT id FROM branch WHERE branch_code='B01'");var auditedVersionId=await Id("SELECT id FROM recipe_version WHERE state='RELEASED' ORDER BY id LIMIT 1");
 async Task<(long Audit,long Action)> Historical(bool closed){
  var audit=await Id($"INSERT INTO branch_audit(branch_id,recipe_version_id,auditor_id,score,result,comment) VALUES({branch},{auditedVersionId},{qa},0,'FAILED','SWEEP52 pre020 owned historical quality fixture, not production history') RETURNING id");
  await new NpgsqlCommand($"INSERT INTO branch_audit_item(branch_audit_id,criterion,expected,actual,passed,critical) VALUES({audit},'SWEEP52 legacy observation','Safe operation','Synthetic mismatch',false,false)",connection).ExecuteNonQueryAsync();
  var closure=closed?$"'CLOSED',now(),{qa},'SWEEP52 historical closure captured before020; retained fixture only'":"'OPEN',null,null,null";
  var action=await Id($"INSERT INTO corrective_action(branch_audit_id,branch_id,description,retraining_required,employee_ids,status,closed_at,closed_by,closure_note) VALUES({audit},{branch},'SWEEP52 pre020 {(closed?"closed":"open")} retraining history fixture',true,ARRAY[{employee}]::bigint[],{closure}) RETURNING id");return(audit,action);
 }
 var closed=await Historical(true);var open=await Historical(false);
 qualityData=new{pre020ObligationTableAbsent,auditedVersionId,closedAuditId=closed.Audit,closedActionId=closed.Action,openAuditId=open.Audit,openActionId=open.Action,employeeId=employee,auditorId=qa,branchId=branch,createdBeforeMigration=20,ledgerBootstrap="022 ledger and023 notification metadata DDL for current DataSeeder only; quality schema remains001-019,020 obligation table absent",provenance="Owned quality schema001-019 with orthogonal022/023 metadata scaffolding; historical action rows inserted while020 table absent, then actual020-026 upgrade; not production snapshot or a new-row legacy relabel."};
 File.WriteAllText(Path.Combine(artifacts,"quality-pre020-fixture.json"),JsonSerializer.Serialize(new{database,preScripts=19,quality=qualityData}));
}
Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_BREWFORGE_API",Path.Combine(root,"backend","src","BrewForge.Api"));
var factory=new BrewForgeApiFactory();factory.EnableBrowserHost(apiPort,frontendPort);var storage=Path.Combine(Path.GetTempPath(),"brewforge-test-videos-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(storage);factory.AttachRetainedBrowserDatabase(database,storage);
try{await factory.InitializeAsync();}catch(InvalidOperationException e)when(e.Message.StartsWith("Retained test database is not ready")){await using var scope=factory.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();}
var snapshots=await factory.WithDbAsync(db=>db.WorkshopEnrollmentRequirements.Where(x=>x.EnrollmentId==enrollmentId).CountAsync());if(snapshots!=0)throw new InvalidOperationException("Existing enrollment acquired new requirements");
File.WriteAllText(Path.Combine(artifacts,"legacy-branch-manifest.json"),JsonSerializer.Serialize(new{database,api="http://localhost:"+apiPort+"/api/v1",frontend="http://localhost:"+frontendPort,preScripts=qualityLegacy?19:23,schema=27,quality=qualityData,enrollmentId,ingredientId,certificateId,receiptCount,countId,snapshots,storage}));Console.WriteLine("LEGACY_UPGRADED_READY "+database);await Task.Delay(Timeout.Infinite);
sealed class LegacyUser:ICurrentUser{public bool IsAuthenticated=>false;public long? UserId=>null;public string? Username=>null;public RoleName? Role=>RoleName.Admin;public long? BranchId=>null;public long? RestrictedToBranchId=>null;}
