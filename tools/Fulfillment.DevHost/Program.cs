using System.Reflection;
using System.Text.Json;
using Fulfillment.Lab;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:5090");
var app = builder.Build();
var root = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "../../src/Fulfillment.Browser/wwwroot"));
var files = new PhysicalFileProvider(root);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ServeUnknownFileTypes = true });

// POST /lab/{method} with the arguments as a JSON array, answered by the same LabApi the browser build exports.
var gate = new SemaphoreSlim(1, 1);
app.MapPost("/lab/{method}", async (string method, HttpRequest req) =>
{
    var m = typeof(LabApi).GetMethod(method, BindingFlags.Public | BindingFlags.Static);
    if (m is null) return Results.NotFound();
    var args = await JsonSerializer.DeserializeAsync<JsonElement[]>(req.Body) ?? [];
    var ps = m.GetParameters();
    var values = ps.Select((p, i) => args[i].Deserialize(p.ParameterType)).ToArray();
    await gate.WaitAsync();
    try { return Results.Content(await (Task<string>)m.Invoke(null, values)!, "application/json"); }
    finally { gate.Release(); }
});
app.Run();
