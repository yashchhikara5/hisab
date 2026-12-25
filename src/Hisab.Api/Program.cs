using Hisab.Api.Auth;
using Hisab.Api.Endpoints;
using Hisab.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");
builder.Services.AddSingleton<IAuthStore>(_ => new AuthStore(connectionString));
builder.Services.AddSingleton<ISourceFileStore>(_ => new SourceFileStore(connectionString));
builder.Services.AddSingleton(_ => new ExceptionStore(connectionString));
builder.Services.AddSingleton(_ => new DashboardStore(connectionString));
builder.Services.AddSingleton(_ => new AlertStore(connectionString));
builder.Services.AddSingleton(_ => new MatchStore(connectionString));
builder.Services.AddSingleton<JwtTokenService>();

var storagePath = StoragePath.Resolve(
    builder.Configuration["Storage:LocalPath"], builder.Environment.ContentRootPath);
builder.Services.AddSingleton<IFileStorage>(_ => new LocalFileStorage(storagePath));

// Multipart cap matches the upload limit enforced while streaming to storage.
var maxUploadBytes = builder.Configuration.GetValue("Uploads:MaxBytes", 200_000_000L);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
    options.MultipartBodyLengthLimit = maxUploadBytes);

var jwt = new JwtTokenService(builder.Configuration);
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwt.SigningKey,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "Hisab API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the token from /api/auth/login or /api/auth/register."
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
        }] = Array.Empty<string>()
    });
});

var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

// Demo UI (no build step): login, dashboard cards, exceptions inbox, upload.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "hisab-api" }))
    .AllowAnonymous();

app.MapAuthEndpoints();
app.MapWorkspaceEndpoints();
app.MapFileEndpoints();
app.MapExceptionEndpoints();
app.MapDashboardEndpoints();
app.MapAlertEndpoints();
app.MapMatchEndpoints();
app.MapDemoEndpoints();

// Demo mode: seed the demo account on a fresh database so the UI
// login works out of the box. Never enable outside a demo.
if (app.Configuration.GetValue("Demo:Seed", false))
{
    var auth = app.Services.GetRequiredService<IAuthStore>();
    if (await auth.GetUserByEmailAsync("demo@hisab.local") is null)
    {
        await auth.RegisterAsync("demo@hisab.local",
            PasswordHasher.Hash("demo-password-123"), "Demo D2C");
        app.Logger.LogInformation("Seeded demo account demo@hisab.local");
    }
}

app.Run();
