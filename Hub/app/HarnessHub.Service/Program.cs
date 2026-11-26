using HarnessHub.Application.Security;
using HarnessHub.Service;
using HarnessHub.Transports;
using HarnessHub.Transports.Diagnostics;
using Microsoft.Extensions.Hosting.WindowsServices;

try
{
    var settings = ServerSettings.Parse(args);
    var worker = args.Contains("--tenant-worker", StringComparer.Ordinal);
    if (args.Contains("--help", StringComparer.Ordinal))
    {
        Console.WriteLine("HarnessHub.Service [--urls URL] [--data-dir PATH] [--desktop-token-file PATH] [--decision-secret-key-file PATH]");
        Console.WriteLine("Default: multi-tenant gateway. The root token authorizes client enrollment only.");
        Console.WriteLine("Environment: HARNESSHUB_SERVER_URL, HARNESSHUB_DATA_DIR, HARNESSHUB_DESKTOP_TOKEN_FILE, HARNESSHUB_DECISION_SECRET_KEY_FILE.");
        Console.WriteLine("Maintenance: --backup-database PATH (explicit legacy backup only); --stop.");
        return 0;
    }
    if (args.Contains("--stop", StringComparer.Ordinal))
        return ServerStopSignal.RequestStop(settings.DataDirectory);
    if (args.Contains("--backup-database", StringComparer.Ordinal))
        return Maintenance.Backup(args, settings);
    if (args.Contains("--bootstrap-demo", StringComparer.Ordinal))
        throw new InvalidOperationException("Demo data cannot be initialized in a gateway root; use a separately enrolled test tenant.");

    var windowsService = OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();
    if (windowsService && !settings.HasExplicitDataDirectory)
        throw new InvalidOperationException("Windows service mode requires an explicit data directory.");

    ServerDataDirectory.EnsureExists(settings.DataDirectory);
    using var instanceLock = new FileStream(Path.Combine(settings.DataDirectory, "server-instance.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    ListenerAvailability.EnsureAvailable(settings.ServerUrl);

    // Consume private launch material before the default configuration providers snapshot
    // environment variables. No PFX is written to disk; Windows TLS may use an OS-managed
    // temporary user key container, while Linux retains an entirely ephemeral private key.
    var workerKey = worker ? Environment.GetEnvironmentVariable(TenantCredential.WorkerKeyEnvironment) : null;
    if (worker) Environment.SetEnvironmentVariable(TenantCredential.WorkerKeyEnvironment, null);
    using var workerCertificate = worker ? WorkerTransport.TakeFromEnvironment() : null;

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory
    });
    builder.WebHost.UseUrls(settings.ServerUrl);
    builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64L * 1024 * 1024);
    if (OperatingSystem.IsWindows() && !worker)
        builder.Services.AddWindowsService(options => options.ServiceName = "HarnessHub");
    builder.Services.AddSingleton(settings);
    builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

    Guid tenantId = default;
    Guid clientId = default;
    if (worker)
    {
        if (!Guid.TryParse(ServerSettings.Argument(args, "--tenant-id"), out tenantId) || tenantId == Guid.Empty ||
            !Guid.TryParse(ServerSettings.Argument(args, "--client-id"), out clientId) || clientId == Guid.Empty ||
            !new Uri(settings.ServerUrl).IsLoopback)
            throw new InvalidOperationException("A tenant worker requires fixed tenant/client identities and a private loopback listener.");
        if (workerKey is null || workerKey.Length != 64 || !workerKey.All(char.IsAsciiHexDigit) || !Console.IsInputRedirected)
            throw new InvalidOperationException("A tenant worker must be launched by its gateway.");
        var workerUri = new Uri(settings.ServerUrl);
        if (workerUri.Scheme != "https") throw new InvalidOperationException("Private worker listeners require pinned loopback HTTPS.");
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Public gateway certificate/endpoints configuration must never cause a worker
            // to inherit an external listener or collide with the gateway's port.
            options.Configure(new ConfigurationBuilder().Build());
            options.Listen(System.Net.IPAddress.Loopback, workerUri.Port, listen => listen.UseHttps(workerCertificate!));
        });
        if (!File.Exists(settings.TokenFile)) throw new InvalidOperationException("The tenant credential file is missing.");
        var token = DesktopTokenFile.ReadOrCreate(settings.TokenFile);
        if (!TenantCredential.TryRead(token, "hht", out var tokenTenant) || tokenTenant != tenantId)
            throw new InvalidOperationException("The worker credential does not match its tenant.");
        builder.Services.AddHostedService<StorageStartupService>();
        builder.Services.AddHarnessHubServer(options =>
        {
            options.AppDataDirectory = settings.DataDirectory;
            options.AllowedHosts = settings.AllowedHosts;
            options.DecisionSecretKeyFile = settings.DecisionSecretKeyFile;
        });
        builder.Services.AddSingleton<IAccessTokenGenerator>(new TenantAccessTokenGenerator(tenantId));
        builder.Services.AddHarnessHubDesktopServer(token);
        builder.Services.AddSingleton(new HarnessHub.Contracts.Desktop.DesktopTenantContext(tenantId));
        builder.Services.AddHostedService<WorkerParentLifetime>();
    }
    else
    {
        // No database or application singleton is created at the root. In particular, a
        // legacy harnesshub.db in this directory remains unopened and unchanged.
        var enrollmentToken = DesktopTokenFile.ReadOrCreate(settings.TokenFile);
        builder.Services.AddSingleton(new TenantRegistry(settings, enrollmentToken));
        builder.Services.AddSingleton<TenantWorkers>();
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<TenantWorkers>());
        builder.Services.AddSingleton<NativeCredentialResolver>();
        builder.Services.AddSingleton<TenantGateway>();
        if (OperatingSystem.IsWindows()) builder.Services.AddHostedService<ServerStopSignal>();
    }

    await using var host = builder.Build();
    if (worker)
    {
        var expectedWorkerKeyHash = TenantCredential.Hash(workerKey!);
        host.UseRouting();
        host.UseHarnessHubRequestDiagnostics();
        host.Use(async (context, next) =>
        {
            var valid = TenantCredential.Matches(context.Request.Headers[TenantCredential.WorkerHeader].ToString(), expectedWorkerKeyHash);
            if (context.Request.Path.StartsWithSegments("/desktop/v1"))
                valid &= Guid.TryParse(context.Request.Headers[HarnessHub.Contracts.Desktop.DesktopProtocol.ClientIdHeader], out var suppliedClient) && suppliedClient == clientId;
            if (!valid)
            {
                context.Response.StatusCode = 401;
                return;
            }
            await next(context);
        });
        host.MapHarnessHubEndpoints();
        host.MapHarnessHubDesktopEndpoints();
    }
    else
    {
        TenantGateway.Map(host, settings);
        if (!windowsService)
        {
            Console.WriteLine($"Tenant gateway URL: {settings.ServerUrl}");
            Console.WriteLine($"Private state directory: {settings.DataDirectory}");
            Console.WriteLine($"Enrollment credential file: {settings.TokenFile}");
        }
    }
    await host.RunAsync();
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"HarnessHub service failed ({exception.GetType().Name}). Check configuration, private-state access and listener availability.");
    return 1;
}
