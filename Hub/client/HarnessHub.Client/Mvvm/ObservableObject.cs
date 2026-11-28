using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace HarnessHub.Client.Mvvm;

/// <summary>Minimal property-change base until a shared MVVM helper is approved.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    private static readonly Action<object> NotifyAllProperties = static target =>
        ((ObservableObject)target).OnPropertyChanged(string.Empty);

    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>
    /// Refreshes all bindings on this instance when the active language changes without retaining <c>this</c>.
    /// </summary>
    protected void ObserveLanguage() =>
        Localization.AppLocalization.Current.RegisterWeak(this, NotifyAllProperties);

    /// <summary>
    /// Refreshes the named properties when the active language changes. The callback captures only
    /// <paramref name="propertyNames"/>, never <c>this</c>, so closed views and models remain collectible.
    /// </summary>
    protected void ObserveLanguage(params string[] propertyNames)
    {
        if (propertyNames.Length == 0)
        {
            ObserveLanguage();
            return;
        }

        var names = propertyNames;
        Localization.AppLocalization.Current.RegisterWeak(this, target =>
        {
            var observable = (ObservableObject)target;
            foreach (var name in names)
            {
                observable.OnPropertyChanged(name);
            }
        });
    }

    /// <summary>
    /// Invokes a static (non-capturing) callback with this instance when the active language changes.
    /// Rejects instance-capturing delegates so subscribers cannot leak via the global localization store.
    /// </summary>
    protected void ObserveLanguage<TTarget>(Action<TTarget> refresh) where TTarget : ObservableObject
    {
        ArgumentNullException.ThrowIfNull(refresh);
        if (refresh.Target is not null
            && (ReferenceEquals(refresh.Target, this)
                || refresh.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length > 0))
        {
            throw new ArgumentException(
                "ObserveLanguage callback must be a static delegate so it does not retain the subscriber.",
                nameof(refresh));
        }

        Localization.AppLocalization.Current.RegisterWeak(this, target => refresh((TTarget)target));
    }
}
