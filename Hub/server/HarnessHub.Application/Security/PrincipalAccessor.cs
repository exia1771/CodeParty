namespace HarnessHub.Application.Security;

public interface IPrincipalAccessor
{
    ExecutionPrincipal Current { get; }

    /// <summary>Pushes a request-scoped principal; dispose restores the previous value.</summary>
    IDisposable Push(ExecutionPrincipal principal);
}

/// <summary>
/// In-process desktop calls default to the local administrator. HTTP and MCP entries push a
/// connector principal for the duration of one request; an external caller can never select
/// the administrator by supplying payload fields.
/// </summary>
public sealed class PrincipalAccessor : IPrincipalAccessor
{
    private readonly AsyncLocal<ExecutionPrincipal?> ambient = new();
    private readonly ExecutionPrincipal administrator;

    public PrincipalAccessor(ExecutionPrincipal administrator)
    {
        this.administrator = administrator;
    }

    public ExecutionPrincipal Current => ambient.Value ?? administrator;

    public IDisposable Push(ExecutionPrincipal principal)
    {
        var previous = ambient.Value;
        ambient.Value = principal;
        return new PopScope(this, previous);
    }

    private sealed class PopScope : IDisposable
    {
        private readonly PrincipalAccessor owner;
        private readonly ExecutionPrincipal? previous;
        private bool disposed;

        public PopScope(PrincipalAccessor owner, ExecutionPrincipal? previous)
        {
            this.owner = owner;
            this.previous = previous;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            owner.ambient.Value = previous;
        }
    }
}
