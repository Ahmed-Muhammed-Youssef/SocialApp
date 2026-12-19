using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.IdentityModel.Tokens;
using Notifications.API.Delivery.Channels;
using Notifications.API.Delivery.Channels.SignalR;
using Notifications.API.Delivery.Worker;
using Notifications.API.Features.Push;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Notifications.API;

public static class DependencyInjection
{
    public const string ConnectionStringName = "NotificationsConnection";
    public const string CorsPolicyName = "AllowSpecificOrigin";

    public static IHostApplicationBuilder AddDatabase(this IHostApplicationBuilder builder)
    {
        string connectionString = builder.Configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is not configured.");

        builder.Services.AddDbContext<NotificationsDbContext>(options => ConfigureDbContext(options, connectionString));
        return builder;
    }

    /// <summary>Shared by the app and <see cref="DesignTimeDbContextFactory"/> so migrations see the same model.</summary>
    public static void ConfigureDbContext(DbContextOptionsBuilder options, string connectionString)
    {
        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
    }

    public static IHostApplicationBuilder AddJwtAuthentication(this IHostApplicationBuilder builder)
    {
        string key = builder.Configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("Jwt:Key is not configured.");
        string issuer = builder.Configuration["Jwt:Issuer"]
            ?? throw new InvalidOperationException("Jwt:Issuer is not configured.");
        string audience = builder.Configuration["Jwt:Audience"]
            ?? throw new InvalidOperationException("Jwt:Audience is not configured.");

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = issuer,
                    ValidAudience = audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                };

                // Allow SignalR web sockets to read access_token from query string
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        var path = context.HttpContext.Request.Path;
                        if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                        {
                            context.Token = accessToken;
                        }
                        return Task.CompletedTask;
                    }
                };
            });

        builder.Services.AddAuthorization();
        return builder;
    }

    public static IHostApplicationBuilder AddInternalApiKeyAuth(this IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<InternalApiKeyOptions>()
            .BindConfiguration(InternalApiKeyOptions.SectionName)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "InternalAuth:ApiKey must be configured.")
            .ValidateOnStart();

        return builder;
    }

    public static IHostApplicationBuilder AddValidation(this IHostApplicationBuilder builder)
    {
        builder.Services.AddValidatorsFromAssemblyContaining<Program>();
        return builder;
    }

    public static IHostApplicationBuilder AddSignalRServices(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<IUserIdProvider, NameIdUserIdProvider>();
        return builder;
    }

    public static IHostApplicationBuilder AddDelivery(this IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOptions<DeliveryWorkerOptions>()
            .BindConfiguration(DeliveryWorkerOptions.SectionName)
            .Validate(o => o.BatchSize > 0, "DeliveryWorker:BatchSize must be positive.")
            .Validate(o => o.PollInterval > TimeSpan.Zero, "DeliveryWorker:PollInterval must be positive.")
            .Validate(o => o.LeaseDuration > TimeSpan.Zero, "DeliveryWorker:LeaseDuration must be positive.")
            .Validate(o => o.ErrorDelay > TimeSpan.Zero, "DeliveryWorker:ErrorDelay must be positive.")
            .ValidateOnStart();

        // Scoped, so a channel may depend on scoped services (e.g. a DbContext).
        builder.Services.AddScoped<IDeliveryChannel, SignalRDeliveryChannel>();
        builder.Services.AddScoped<IDeliveryProcessor, DeliveryProcessor>();
        builder.Services.AddScoped<NotificationFactory>();
        builder.Services.AddScoped<NotificationDeliveryFactory>();
        builder.Services.AddSingleton<DeliverySignal>();
        builder.Services.AddHostedService<DeliveryWorker>();
        return builder;
    }

    public static IHostApplicationBuilder AddCorsPolicy(this IHostApplicationBuilder builder)
    {
        string[] origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
            ?? ["http://localhost:4200", "https://localhost:4200"];

        builder.Services.AddCors(options =>
        {
            options.AddPolicy(CorsPolicyName, policy =>
                policy.WithOrigins(origins)
                      .AllowAnyMethod()
                      .AllowAnyHeader()
                      .AllowCredentials());
        });

        return builder;
    }

    public static IHostApplicationBuilder AddHealthChecksServices(this IHostApplicationBuilder builder)
    {
        builder.Services.AddHealthChecks()
            .AddDbContextCheck<NotificationsDbContext>("db", tags: ["live", "ready"]);
        return builder;
    }

    public static IHostApplicationBuilder AddObservability(this IHostApplicationBuilder builder)
    {
        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(builder.Environment.ApplicationName))
            .WithTracing(tracing => tracing
                .AddHttpClientInstrumentation()
                .AddAspNetCoreInstrumentation()
                .AddEntityFrameworkCoreInstrumentation())
            .WithMetrics(metrics => metrics
                .AddHttpClientInstrumentation()
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation());

        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeScopes = true;
            options.IncludeFormattedMessage = true;
        });

        return builder;
    }
}
