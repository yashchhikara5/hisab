var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
var app = builder.Build();
app.UseSwagger(); app.UseSwaggerUI();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "hisab-api" }));
// TODO weekend 1: auth + workspaces, upload (pre-signed URL + hash dedupe),
// exceptions inbox, dashboard aggregates. See docs/ROADMAP.md.
app.MapGet("/api/exceptions", () => Results.Ok(Array.Empty<object>()));
app.Run();
