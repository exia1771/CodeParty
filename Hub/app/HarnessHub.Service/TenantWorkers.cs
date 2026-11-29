using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Diagnostics;
using HarnessHub.Transports.Diagnostics;
using Microsoft.Extensions.Logging;

namespace HarnessHub.Service;

internal sealed record TenantWorker(Uri Address, string InternalKey, HttpClient Client, Process Process, Task DrainOutput, Task DrainError);

/// <summary>One OS process per tenant isolates process-static application and MCP state.</summary>
internal sealed class TenantWorkers(
    TenantRegistry registry,
    IHostApplicationLifetime lifetime,
    ILogger<TenantWorkers> logger) : IHostedService, IDisposable
{
    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TenantWorker? Worker { get; set; }
    }

    private readonly ConcurrentDictionary<Guid, Slot> slots = new();
    private readonly SemaphoreSlim startupSlots = new(4, 4);
    private bool stopping;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<TenantWorker> GetAsync(TenantRecord tenant, CancellationToken cancellationToken)
    {
        if (stopping) throw new GatewayFailure(503, "SERVICE_UNREACHABLE", "The tenant gateway is stopping.");
        var slot = slots.GetOrAdd(tenant.TenantId, _ => new Slot());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        await slot.Gate.WaitAsync(cancellation.Token);
        try
        {
            if (slot.Worker is { } running && !running.Process.HasExited) return running;
            if (slot.Worker is { } exited)
            {
                await StopWorkerAsync(exited);
                slot.Worker = null;
            }
            await startupSlots.WaitAsync(cancellation.Token);
            try
            {
                var worker = StartWorker(tenant);
                slot.Worker = worker;
                try { await WaitReadyAsync(worker, cancellation.Token); }
                catch
                {
                    await StopWorkerAsync(worker);
                    slot.Worker = null;
                    throw;
                }
                return worker;
            }
            finally { startupSlots.Release(); }
        }
        finally { slot.Gate.Release(); }
    }

    private TenantWorker StartWorker(TenantRecord tenant)
    {
        var port = AvailablePort();
        var address = new Uri($"https://127.0.0.1:{port}");
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var certificate = WorkerTransport.CreateCertificate();
        var client = WorkerTransport.CreatePinnedClient(certificate.GetCertHash(HashAlgorithmName.SHA256));
        var start = StartInfo();
        start.ArgumentList.Add("--tenant-worker");
        start.ArgumentList.Add("--tenant-id");
        start.ArgumentList.Add(tenant.TenantId.ToString("D"));
        start.ArgumentList.Add("--client-id");
        start.ArgumentList.Add(tenant.ClientId.ToString("D"));
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add(address.ToString());
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(registry.DirectoryFor(tenant));
        start.ArgumentList.Add("--desktop-token-file");
        start.ArgumentList.Add(registry.TokenFileFor(tenant));
        start.Environment[TenantCredential.WorkerKeyEnvironment] = key;
        start.Environment[WorkerTransport.CertificateEnvironment] = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx));
        // Never inherit a caller-specified listener configuration or management credential.
        start.Environment.Remove("HARNESSHUB_SERVER_URL");
        start.Environment.Remove("HARNESSHUB_DESKTOP_TOKEN_FILE");
        start.Environment.Remove("HARNESSHUB_ALLOWED_HOSTS");
        // Each tenant must resolve its own key; a gateway-wide key file would make one
        // leaked key decrypt every tenant's stored Decision / Key Vault credentials.
        start.Environment.Remove("HARNESSHUB_DECISION_SECRET_KEY_FILE");
        start.Environment.Remove("HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE");
        try
        {
            var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start a tenant worker.");
            _ = process.Handle;
            return new TenantWorker(address, key, client, process, DrainAsync(process.StandardOutput), DrainAsync(process.StandardError));
        }
        catch { client.Dispose(); throw; }
        finally
        {
            start.Environment.Remove(WorkerTransport.CertificateEnvironment);
            start.Environment.Remove(TenantCredential.WorkerKeyEnvironment);
        }
    }

    private static ProcessStartInfo StartInfo()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The service executable path is unavailable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // dotnet Service.dll is supported as well as the published/self-contained apphost.
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        return start;
    }

    private async Task WaitReadyAsync(TenantWorker worker, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        while (!deadline.IsCancellationRequested)
        {
            if (worker.Process.HasExited)
                throw new GatewayFailure(503, "SERVICE_UNREACHABLE", "The tenant service could not start.");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(worker.Address, "/health/ready"));
                request.Headers.Add(TenantCredential.WorkerHeader, worker.InternalKey);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await worker.Client.SendAsync(request, attempt.Token);
                if (response.IsSuccessStatusCode)
                {
                    using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(attempt.Token), cancellationToken: attempt.Token);
                    if (document.RootElement.GetProperty("status").GetString() == "ready") return;
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            await Task.Delay(100, deadline.Token);
        }
        throw new GatewayFailure(503, "SERVICE_UNREACHABLE", "The tenant service is not ready; retry shortly.");
    }

    private async Task DrainAsync(StreamReader reader)
    {
        // Worker stdout may include framework logs. Only lines carrying the allowlisted diagnostic
        // envelope are re-emitted; every other line is drained and discarded, so payloads, exception
        // text and credentials never enter gateway logs or unbounded in-memory buffers.
        var buffer = new char[2048];
        var line = new StringBuilder(512);
        var overflow = false;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory());
                if (read == 0) break;
                for (var index = 0; index < read; index++)
                {
                    var character = buffer[index];
                    if (character == '\n')
                    {
                        if (!overflow) WorkerDiagnosticLog.Write(line.ToString(), logger);
                        line.Clear();
                        overflow = false;
                    }
                    else if (character != '\r')
                    {
                        if (line.Length >= WorkerDiagnosticProtocol.MaxLineLength)
                        {
                            line.Clear();
                            overflow = true;
                        }
                        else
                        {
                            line.Append(character);
                        }
                    }
                }
            }

            if (!overflow && line.Length > 0) WorkerDiagnosticLog.Write(line.ToString(), logger);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static int AvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        await Task.WhenAll(slots.Values.Select(async slot =>
        {
            await slot.Gate.WaitAsync(CancellationToken.None);
            try
            {
                if (slot.Worker is { } worker) await StopWorkerAsync(worker);
                slot.Worker = null;
            }
            finally { slot.Gate.Release(); }
        }));
    }

    private static async Task StopWorkerAsync(TenantWorker worker)
    {
        try
        {
            if (!worker.Process.HasExited)
            {
                // The inherited pipe also closes on an abrupt gateway death.
                worker.Process.StandardInput.Close();
                using var graceful = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                try { await worker.Process.WaitForExitAsync(graceful.Token); }
                catch (OperationCanceledException)
                {
                    if (!OperatingSystem.IsWindows() && !worker.Process.HasExited)
                        _ = SendSignal(worker.Process.Id, 15);
                    using var final = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    try { await worker.Process.WaitForExitAsync(final.Token); }
                    catch (OperationCanceledException)
                    {
                        if (!worker.Process.HasExited) worker.Process.Kill(entireProcessTree: true);
                        await worker.Process.WaitForExitAsync();
                    }
                }
            }
            await Task.WhenAll(worker.DrainOutput, worker.DrainError);
        }
        finally { worker.Client.Dispose(); worker.Process.Dispose(); }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);

    public void Dispose()
    {
        startupSlots.Dispose();
        foreach (var slot in slots.Values) slot.Gate.Dispose();
    }
}

internal sealed class WorkerParentLifetime(IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pipeClosed = Task.Run(() =>
        {
            var buffer = new char[256];
            while (Console.In.Read(buffer, 0, buffer.Length) != 0) { }
        }, CancellationToken.None);
        try
        {
            await pipeClosed.WaitAsync(stoppingToken);
            if (!stoppingToken.IsCancellationRequested) lifetime.StopApplication();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
