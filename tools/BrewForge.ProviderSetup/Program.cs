using System.Security.Cryptography;
using System.Text.Json.Nodes;

if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This local Windows setup helper uses the Windows User Secrets directory. Use dotnet user-secrets on other systems.");
if(args.Length!=1 || !Uri.TryCreate(args[0],UriKind.Absolute,out var subject) || subject.Scheme is not ("mailto" or "https"))
 throw new ArgumentException("Supply the test operator's mailto: or https VAPID subject; no credentials.");
var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Microsoft","UserSecrets","BrewForge.Api.Local");
var file=Path.Combine(directory,"secrets.json");
Directory.CreateDirectory(directory);
var initial=File.Exists(file)?await File.ReadAllBytesAsync(file):[];
var existing=initial.Length>0?JsonNode.Parse(initial)!.AsObject():new JsonObject();
bool HasKey(string key)=>existing.ContainsKey("WebPush:"+key) || existing["WebPush"]?[key] is not null;
if(HasKey("PrivateKey") || HasKey("PublicKey")) throw new InvalidOperationException("Existing VAPID configuration retained; no keys were overwritten.");
using var ecdsa=ECDsa.Create(ECCurve.NamedCurves.nistP256);
var parameters=ecdsa.ExportParameters(true);
var point=new byte[65];point[0]=4;parameters.Q.X!.CopyTo(point,1);parameters.Q.Y!.CopyTo(point,33);
static string B64(byte[] b)=>Convert.ToBase64String(b).TrimEnd('=').Replace('+','-').Replace('/','_');
existing["WebPush:PublicKey"]=B64(point);existing["WebPush:PrivateKey"]=B64(parameters.D!);
if(!HasKey("Subject"))existing["WebPush:Subject"]=subject.AbsoluteUri;
// FileShare.None prevents another setup writer from interleaving the read/modify/write operation.
// This helper is local setup only; it never calls a provider or starts the API.
await using(var stream=new FileStream(file,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)){
 var current=new byte[stream.Length];await stream.ReadExactlyAsync(current);
 if(!current.AsSpan().SequenceEqual(initial))throw new InvalidOperationException("Configuration changed; no settings were overwritten.");
 stream.Position=0;await System.Text.Json.JsonSerializer.SerializeAsync(stream,existing,new System.Text.Json.JsonSerializerOptions{WriteIndented=true});stream.SetLength(stream.Position);
}
CryptographicOperations.ZeroMemory(parameters.D!);
Console.WriteLine("Test VAPID key pair stored in backend User Secrets. Existing non-push settings retained; no provider was contacted. Private key not printed.");
