using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Identity;
using BrewForge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

var root=Path.GetFullPath(args.Single());
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
var frontend=Path.Combine(root,"frontend");
var state=Path.Combine(frontend,"e2e-private");
using var origin=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(state,"provider-20261126-legacy-origin.json")));
var o=origin.RootElement;
if(o.GetProperty("sourceCommit").GetString()!="8aa1fc2ac65b7c5f30307d3a04280c3f1c42b69a" || !o.GetProperty("pre020TableAbsent").GetBoolean()) throw new InvalidOperationException("Missing historical provenance");
var factory=new BrewForgeApiFactory();
factory.EnableBrowserHost(5114,5176);
factory.AttachRetainedBrowserDatabase(o.GetProperty("database").GetString()!,o.GetProperty("storage").GetString()!);
// Startup initialization is disabled by AttachRetainedBrowserDatabase. No browser is opened until upgrade finishes.
await using(var scope=factory.Services.CreateAsyncScope()) {
 var db=scope.ServiceProvider.GetRequiredService<BrewForgeDbContext>();
 var connection=db.Database.GetDbConnection(); await connection.OpenAsync();
 using var cmd=connection.CreateCommand();
 cmd.CommandText="SELECT to_regclass('public.retraining_obligation') IS NULL";
 var before=(bool)(await cmd.ExecuteScalarAsync())!;
 if(before) await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().ApplySchemaAsync();
 // No seeding: historical users/actions/cycles/media remain the original fixture.
}
await factory.InitializeAsync();
var manifest=new {runId="PROVIDER_20261126_LEGACY",database=factory.TestDatabaseName,storage=factory.VideoRoot,api="http://localhost:5114/api/v1",frontend="http://localhost:5176",environment="Testing",retained=true,sourceCommit=o.GetProperty("sourceCommit").GetString(),upgraded=true,seedDuringUpgrade=false};
await File.WriteAllTextAsync(Path.Combine(state,"provider-20261126-legacy-host.json"),JsonSerializer.Serialize(manifest));
var viteInfo=new ProcessStartInfo("node"){WorkingDirectory=frontend,UseShellExecute=false,CreateNoWindow=true};
foreach(var a in new[]{"node_modules/vite/bin/vite.js","--host","localhost","--port","5176","--strictPort"}) viteInfo.ArgumentList.Add(a);
viteInfo.Environment["VITE_API_BASE_URL"]=manifest.api;
using var vite=Process.Start(viteInfo)!;
using var http=new HttpClient();
for(var n=0;n<100;n++){if(vite.HasExited)throw new InvalidOperationException("FE port unavailable");try{if((await http.GetAsync(manifest.frontend)).IsSuccessStatusCode)break;}catch(HttpRequestException){}await Task.Delay(200);}
var commandPath=Path.Combine(state,"provider-20261126-legacy-command.json");string? last=null;
Console.WriteLine("LEGACY_UPGRADED_READY database="+factory.TestDatabaseName);
try {
 while(!vite.HasExited){
  if(File.Exists(commandPath)){
   var raw=await File.ReadAllTextAsync(commandPath);
   if(raw!=last){
    using var command=JsonDocument.Parse(raw); last=raw;
    var id=command.RootElement.GetProperty("id").GetString()!;
    if(!Regex.IsMatch(id,"^[a-zA-Z0-9_-]+$")) throw new InvalidOperationException("Unsafe ID");
    var info=new ProcessStartInfo("node"){WorkingDirectory=frontend,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
    foreach(var a in new[]{"node_modules/@playwright/test/cli.js","test","--config","playwright.merge-review.config.ts","--output","merge-legacy-test-results","79-legacy-upgrade"}) info.ArgumentList.Add(a);
    info.Environment["E2E_BASE_URL"]=manifest.frontend;info.Environment["E2E_APPROVED_API_BASE_URL"]=manifest.api;
    info.Environment["E2E_USE_ISOLATED_HOST"]="true"; info.Environment["E2E_ASSERTIONS_ONLY"]="true";
    info.Environment["E2E_OPERATIONAL_HOST_MANIFEST"]="e2e-private/provider-20261126-legacy-host.json";
    info.Environment["E2E_EXPECTED_BE_COMMIT"]="cfcd67f708ebd856237609506624d5de21ac2830";
    foreach(var role in Enum.GetValues<RoleName>()){
     var code=Regex.Replace(role.ToString(),"(?<!^)([A-Z])","_$1").ToUpperInvariant();
     info.Environment[$"E2E_{code}_USERNAME"]=TestUsers.For(role);info.Environment[$"E2E_{code}_PASSWORD"]=BrewForgeApiFactory.SeedPassword;
    }
    using var p=Process.Start(info)!;var stdout=p.StandardOutput.ReadToEndAsync();var stderr=p.StandardError.ReadToEndAsync();
    await p.WaitForExitAsync();await File.WriteAllTextAsync(Path.Combine(state,"provider-20261126-legacy-browser-"+id+".log"),await stdout+await stderr);
    Console.WriteLine("LEGACY_BROWSER_FINISHED "+id+" exit="+p.ExitCode);
   }
  }
  await Task.Delay(300);
 }
} finally { if(!vite.HasExited) vite.Kill(entireProcessTree:true); }
