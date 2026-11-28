using HarnessHub.Contracts.Localization;

namespace HarnessHub.Application.Localization;

/// <summary>Per-request display language context isolated across async execution flows.</summary>
public interface IRequestLanguageAccessor
{
    string? Current { get; }
    IDisposable BeginScope(string? language);
}

public static class RequestLanguageContext
{
    private static readonly AsyncLocal<string?> CurrentLanguage = new();

    public static string? Current => CurrentLanguage.Value;

    public static IDisposable BeginScope(string? language)
    {
        var previous = CurrentLanguage.Value;
        CurrentLanguage.Value = HarnessLanguage.Normalize(language);
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                CurrentLanguage.Value = previous;
            }
        }
    }
}

public sealed class RequestLanguageAccessor : IRequestLanguageAccessor
{
    public string? Current => RequestLanguageContext.Current;
    public IDisposable BeginScope(string? language) => RequestLanguageContext.BeginScope(language);
}
