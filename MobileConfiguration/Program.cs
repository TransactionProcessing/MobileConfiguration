using HealthChecks.UI.Client;
using HealthMonitoring.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using MobileConfiguration.Database;
using MobileConfiguration.DataTransferObjects;
using MobileConfiguration.Repository;
using NLog;
using NLog.Extensions.Logging;
using Sentry.Extensibility;
using TransactionProcessing.Shared.EntityFramework;
using TransactionProcessing.Shared.Extensions;
using TransactionProcessing.Shared.General;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.Shared.Logger.TennantContext;
using TransactionProcessing.Shared.Middleware;
using TransactionProcessing.Shared.Serialisation;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TransactionProcessing.ApiDefaults;
using TransactionProcessing.CertificateDefaults;
using TransactionProcessing.UnionResults;
using TransactionProcessing.UnionResults.AspNetCore;
using MobileConfiguration.OpenApi;
using TransactionProcessing.ConfigurationService;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

IConfigurationRoot configuration = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    .AddJsonFile("/home/txnproc/config/appsettings.json", true, true)
    .AddJsonFile($"/home/txnproc/config/appsettings.{builder.Environment.EnvironmentName}.json", optional: true)
    .AddJsonFile($"/home/txnproc/config/appsettings.local.json", optional: true)
    .AddEnvironmentVariables()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["HealthMonitoring:Service:Version"] = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
    }).Build();

ConfigurationReader.Initialise(configuration);

// Configure Sentry on the webBuilder using the config snapshot.
var sentrySection = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "Dsn", "N/A");
if (sentrySection != "N/A")
{
    // Replace the condition below if you intended to only enable Sentry in certain environments.
    if (builder.Environment.IsDevelopment() == false)
    {
        builder.WebHost.UseSentry(o =>
        {
            o.Dsn = sentrySection;
            o.SendDefaultPii = true;
            o.MaxRequestBodySize = RequestSize.Always;
            o.CaptureBlockingCalls = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "CaptureBlockingCalls", false);
            o.IncludeActivityData = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "IncludeActivityData", false);
            o.Release = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        });
    }
}


String contentRoot = Directory.GetCurrentDirectory();

String nlogConfigPath = Path.Combine(contentRoot, "nlog.config");

LogManager.Setup(b =>
{
    b.SetupLogFactory(setup =>
    {
        setup.AddCallSiteHiddenAssembly(typeof(NlogLogger).Assembly);
        setup.AddCallSiteHiddenAssembly(typeof(TransactionProcessing.Shared.Logger.Logger).Assembly);
        setup.AddCallSiteHiddenAssembly(typeof(TenantMiddleware).Assembly);
    });
    b.LoadConfigurationFromFile(nlogConfigPath);
});

ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
{
    builder.ClearProviders();
    builder.AddNLog(); // bridges Microsoft ILogger to NLog
});
LogManager.Setup().LoadConfigurationFromFile("NLog.config");
NLog.Logger logger = LogManager.GetLogger("MobileConfiguration");
TransactionProcessing.Shared.Logger.Logger.Initialise(logger, "MobileConfiguration");

builder.Host.UseWindowsService();

// Now get the values from the config
bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
IReadOnlySet<IConfigurationProvider> trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration =>
{
    configuration.AddConfigurationService(options => {
        string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
        string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
            ? configuration["ConfigurationHost:BaseAddress"]!
            : configServiceUrl;
        options.BaseAddress = new Uri(baseAddress);
        options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
        options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;

        if (isIntegrationTest) {
            options.HttpClient = new HttpClient(new HttpClientHandler {
                                                                          ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
                                                                      });
        }
    });

    configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                            ["HealthMonitoring:Service:Version"] =
                                                                                Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                        });

    // Add any other sources you want the endpoint to include here.

});
builder.Configuration.AddEnvironmentVariables();

builder.WebHost.ConfigureTransactionProcessingHttps();

String path = Assembly.GetExecutingAssembly().Location;
path = Path.GetDirectoryName(path);
builder.Configuration.SetBasePath(path)
       .AddJsonFile("hosting.json", optional: true)
       .AddJsonFile($"hosting.{builder.Environment.EnvironmentName}.json", optional: true)
       .AddEnvironmentVariables();
// Add services to the container.

builder.Services.AddHttpContextAccessor();
builder.Services.AddAuthorization();
// Use minimal APIs and handler pattern instead of MVC controllers
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddScoped<TenantContext>();
builder.Services.AddSingleton<IConfigurationRepository, ConfigurationRepository>();
builder.Services.AddSingleton(typeof(IDbContextResolver<>), typeof(DbContextResolver<>));
Boolean isInMemoryDatabase = Boolean.Parse(ConfigurationReader.GetValue("AppSettings", "InMemoryDatabase"));

if (isInMemoryDatabase) {
    builder.Services.AddDbContext<ConfigurationContext>(builder => builder.UseInMemoryDatabase("ConfigurationDatabaseTest"));
}
else {
    SqlServerRetryOptions retryOptions;
    try
    {
        retryOptions = ConfigurationReader.GetSection<SqlServerRetryOptions>("AppSettings:SqlServerRetry");
    }
    catch (KeyNotFoundException)
    {
        retryOptions = null;
    }

    if (retryOptions != null)
    {
        builder.Services.AddDbContext<ConfigurationContext>(options => options.UseSharedSqlServer<ConfigurationContext>(ConfigurationReader.GetConnectionString("ConfigurationDatabase"), retry => {
            retry.AdditionalTransientErrorNumbers = retryOptions.AdditionalTransientErrorNumbers;
            retry.MaxRetryCount = retryOptions.MaxRetryCount;
            retry.MaxRetryDelay = retryOptions.MaxRetryDelay;
        }));
    }
    else
    {
        builder.Services.AddDbContext<ConfigurationContext>(options => options.UseSqlServer(ConfigurationReader.GetConnectionString("ConfigurationDatabase"), retry => {
            retry.EnableRetryOnFailure();
        }));
    }
}
bool logRequests = ConfigurationReader.GetValueOrDefault<Boolean>("MiddlewareLogging", "LogRequests", true);
bool logResponses = ConfigurationReader.GetValueOrDefault<Boolean>("MiddlewareLogging", "LogResponses", true);
LogLevel middlewareLogLevel = ConfigurationReader.GetValueOrDefault("MiddlewareLogging", "MiddlewareLogLevel", LogLevel.Warning);

RequestResponseMiddlewareLoggingConfig config = new(middlewareLogLevel, logRequests, logResponses);

builder.Services.AddSingleton(config);

builder.Services.AddSingleton<IStringSerialiser, SystemTextJsonSerializer>();
builder.Services.AddSingleton<Func<Object, String>>(_ => obj => StringSerialiser.Serialise(obj));
builder.Services.AddSingleton<Func<String, Type, Object>>(_ => (str, type) => StringSerialiser.DeserializeObject<Object>(str, type));
builder.Services.AddSingleton(SystemTextJsonSerializer.GetDefaultJsonSerializerOptions());
builder.Services.ConfigureHttpJsonOptions(options => {
    JsonSerializerConfiguration.ConfigureMinimalApi(options.SerializerOptions);
});
builder.Services.AddHealthChecks().AddSqlServer(
    connectionString: ConfigurationReader.GetConnectionString("ConfigurationDatabase"),
    healthQuery: "SELECT 1;",
    name: "Config Database Server",
    failureStatus: HealthStatus.Degraded,
    tags: new[] { "db", "sql", "sqlserver" });

builder.Services.AddHealthMonitoringRegistration(configuration);

builder.Services.AddApiDefaults(options => {
    options.Title = "Mobile Configuration";
    options.Description = "API to maintain all aspects of mobile device configuration";
});
builder.Services.AddUnionResults(options => options.Map(ErrorType.Failure, StatusCodes.Status400BadRequest));
builder.Services.AddOpenApi(options =>
{
    options.AddOperationTransformer(new MobileConfigurationExamplesOperationTransformer());
});

var app = builder.Build();

var serialiser = app.Services.GetRequiredService<IStringSerialiser>();
StringSerialiser.Initialise(serialiser);

app.UseMiddleware<TenantMiddleware>();

app.UseApiDefaults();

// Configure the HTTP request pipeline.
app.UseAuthorization();

app.AddRequestResponseLogging();
app.AddExceptionHandler();


// Minimal API endpoints (handler pattern)
String configBaseRoute = "/api/transactionmobile/configuration";
app.MapConfigurationEndpoint(trackedProviders);
var configurationApi = app.MapGroup(configBaseRoute).AddUnionResultFilter();

configurationApi.MapPost(String.Empty, MobileConfiguration.Handlers.TransactionMobileConfigurationHandler.PostConfiguration)
    .WithName("CreateTransactionMobileConfiguration")
    .WithTags("Mobile Configuration")
    .WithSummary("Create a mobile configuration")
    .WithDescription("Creates a Transaction Mobile configuration. Persistence failures return a Problem Details response with status 400.")
    .Accepts<Configuration>("application/json")
    .ProducesUnionResult();
configurationApi.MapGet("/{id}", MobileConfiguration.Handlers.TransactionMobileConfigurationHandler.GetConfiguration)
    .WithName("GetTransactionMobileConfiguration")
    .WithTags("Mobile Configuration")
    .WithSummary("Get a mobile configuration")
    .WithDescription("Returns the Transaction Mobile configuration for the supplied identifier. The response contains the configured client secret.")
    .ProducesUnionResult<ConfigurationResponse>();
configurationApi.MapPut("/{id}", MobileConfiguration.Handlers.TransactionMobileConfigurationHandler.PutConfiguration)
    .WithName("UpsertTransactionMobileConfiguration")
    .WithTags("Mobile Configuration")
    .WithSummary("Create or update a mobile configuration")
    .WithDescription("Updates the Transaction Mobile configuration for the supplied identifier, or creates it if it does not exist. For an existing record, the path identifier selects the record.")
    .Accepts<Configuration>("application/json")
    .ProducesUnionResult();

String loggingBaseRoute = "/api/transactionmobile/logging";

app.MapPost(loggingBaseRoute, MobileConfiguration.Handlers.TransactionMobileLoggingHandler.PostLogging)
    .WithName("SubmitTransactionMobileLogs")
    .WithTags("Mobile Logging")
    .WithSummary("Submit mobile log messages")
    .WithDescription("Writes the submitted log messages to the service logger. The messages are not stored in the configuration database.")
    .Accepts<List<LogMessage>>("application/json")
    .Produces(StatusCodes.Status200OK);

app.MapHealthChecks("health",
    new HealthCheckOptions
    {
        Predicate = _ => true,
        ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse
    })
    .WithName("HealthCheck")
    .WithTags("Health")
    .WithSummary("Check service and dependency health")
    .WithDescription("Returns health-check details for the service and its configured dependencies.");
app.MapHealthChecks("healthui",
    new HealthCheckOptions
    {
        Predicate = _ => true,
        ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
    })
    .WithName("HealthCheckUi")
    .WithTags("Health")
    .WithSummary("Get health details for the monitoring UI")
    .WithDescription("Returns health-check data formatted for the health monitoring UI.");

InitializeDatabase(app).Wait(CancellationToken.None);

app.Run();


async Task InitializeDatabase(IApplicationBuilder app)
{
    using (IServiceScope serviceScope = app.ApplicationServices.GetService<IServiceScopeFactory>().CreateScope())
    {
        ConfigurationContext dbContext = serviceScope.ServiceProvider.GetRequiredService<ConfigurationContext>();
        
        if (dbContext!= null && dbContext.Database.IsRelational())
        {
            await dbContext.MigrateAsync(CancellationToken.None);
        }
    }
}


public static class JsonSerializerConfiguration
{
    public static void ConfigureMinimalApi(JsonSerializerOptions serializerOptions)
    {
        var defaultOptions = SystemTextJsonSerializer.GetDefaultJsonSerializerOptions();
        serializerOptions.PropertyNamingPolicy = defaultOptions.PropertyNamingPolicy;
        serializerOptions.DictionaryKeyPolicy = defaultOptions.DictionaryKeyPolicy;
        serializerOptions.ReferenceHandler = defaultOptions.ReferenceHandler;
        serializerOptions.WriteIndented = defaultOptions.WriteIndented;
        serializerOptions.Converters.Add(new DateTimeSpaceConverter());
    }
}
