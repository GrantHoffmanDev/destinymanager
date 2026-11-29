#:sdk Microsoft.NET.Sdk.Web
// Local test server for the website, served under /destinymanager/ like GitHub Pages.
// Usage: dotnet run tools/serve.cs -- <published wwwroot folder> [port]
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

var root = Path.GetFullPath(args.Length > 0 ? args[0] : "publish/wwwroot");
var port = args.Length > 1 ? args[1] : "5199";
var files = new PhysicalFileProvider(root);
var types = new FileExtensionContentTypeProvider();
types.Mappings[".wasm"] = "application/wasm";
types.Mappings[".dat"] = "application/octet-stream";

var app = WebApplication.Create();
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files, RequestPath = "/destinymanager" });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = files,
    RequestPath = "/destinymanager",
    ContentTypeProvider = types,
    ServeUnknownFileTypes = true,
});
app.MapGet("/", () => Results.Redirect("/destinymanager/"));
Console.WriteLine($"Serving {root} at http://localhost:{port}/destinymanager/");
app.Run($"http://localhost:{port}");
