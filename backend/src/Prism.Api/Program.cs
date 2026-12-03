using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Prism.Api.Data;
using Prism.Api.Services;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog((ctx, lc) => lc.ReadFrom.Configuration(ctx.Configuration).WriteTo.Console());
var cfg = builder.Configuration;

// ---------------- database ----------------
builder.Services.AddDbContext<PrismDbContext>(o =>
{
    var provider = cfg["Database:Provider"] ?? "Sqlite";
    if (provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
        o.UseNpgsql(cfg.GetConnectionString("Postgres"));
    else
        o.UseSqlite(cfg.GetConnectionString("Sqlite") ?? "Data Source=prism.db");
});

// ---------------- identity & auth ----------------
builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.Password.RequiredLength = 8;
        o.Password.RequireNonAlphanumeric = true;
        o.User.RequireUniqueEmail = true;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<PrismDbContext>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = cfg["Jwt:Issuer"],
        ValidateAudience = true, ValidAudience = cfg["Jwt:Audience"],
        ValidateIssuerSigningKey = true, IssuerSigningKey = TokenService.SigningKey(cfg),
        ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
        RoleClaimType = System.Security.Claims.ClaimTypes.Role, NameClaimType = "name",
    };
});
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = int.Parse(cfg["RateLimit:LoginPerMinute"] ?? "10"), Window = TimeSpan.FromMinutes(1) }));
});

// ---------------- application services ----------------
builder.Services.AddSingleton<Clock>();
builder.Services.AddSingleton<ReferenceData>();
builder.Services.AddSingleton<WorkerSignal>();
builder.Services.AddScoped<SettingsService>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<ClaimProcessor>();
builder.Services.AddScoped<ClaimIntake>();
builder.Services.AddScoped<MemberPipeline>();
builder.Services.AddScoped<DataSeeder>();
builder.Services.AddHttpClient<MlClient>(c =>
{
    c.BaseAddress = new Uri(cfg["Ml:BaseUrl"] ?? "http://127.0.0.1:8000");
    c.Timeout = TimeSpan.FromSeconds(double.Parse(cfg["Ml:TimeoutSeconds"] ?? "20"));
});
if (!string.Equals(cfg["Worker:Enabled"], "false", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddHostedService<ClaimWorker>();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

builder.Services.AddControllers().AddJsonOptions(o =>
{
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddOpenApi();
builder.Services.AddCors(o => o.AddPolicy("frontend", p => p
    .WithOrigins((cfg["Cors:Origins"] ?? "http://localhost:5173").Split(',', StringSplitOptions.RemoveEmptyEntries))
    .AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

// ---------------- pipeline ----------------
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});
app.UseSerilogRequestLogging();
app.UseCors("frontend");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi();
app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "PRISM API v1"));
app.MapControllers();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<DataSeeder>().RunAsync();

app.Run();

public partial class Program;
