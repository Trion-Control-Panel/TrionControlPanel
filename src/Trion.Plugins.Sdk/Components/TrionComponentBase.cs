using Microsoft.AspNetCore.Components;

namespace Trion.Plugins.Sdk.Components;

/// <summary>
/// A base for module components that refresh on a timer or listen to host events, so none
/// of them needs its own Timer and Dispose code. <c>@inherits TrionComponentBase</c>, then:
/// <code>
/// protected override void OnInitialized()
/// {
///     Every(TimeSpan.FromSeconds(5), RefreshAsync);           // re-renders after each tick
///     Log.EntryAdded += OnEntry;
///     WhenDisposed(() => Log.EntryAdded -= OnEntry);          // undone when the page closes
/// }
/// </code>
/// Everything registered stops when the component is disposed; <see cref="Disposing"/> is
/// cancelled at the same moment, for work in flight. SDK 2.6.
/// </summary>
public abstract class TrionComponentBase : ComponentBase, IDisposable
{
    private readonly List<Action>            _cleanups = [];
    private readonly CancellationTokenSource _cts      = new();
    private bool _disposed;

    [Inject] private IServiceProvider HostServices { get; set; } = default!;

    private Trion.Plugins.Sdk.Localization.ITrionLanguage? _language;

    /// <summary>
    /// A text of this module in the language of the person looking at the page: <c>@T("Restart web server")</c>,
    /// <c>@T("Update to {0}", version)</c>. Written in English; the module's <c>Localization/de.json</c> (and one per
    /// other language Trion offers) holds the translations. Trion decides the language, never the module. SDK 2.8.
    /// </summary>
    protected string T(string english, params object?[] args)
    {
        _language ??= HostServices.GetService(typeof(Trion.Plugins.Sdk.Localization.ITrionLanguage)) as Trion.Plugins.Sdk.Localization.ITrionLanguage;
        return Trion.Plugins.Sdk.Localization.PluginTexts.For(GetType().Assembly).Get(_language?.Current ?? "en", english, args);
    }

    /// <summary>Cancelled when the component is disposed.</summary>
    protected CancellationToken Disposing => _cts.Token;

    /// <summary>True while an action started with <see cref="RunAsync"/> runs (to disable buttons).</summary>
    protected bool Busy { get; private set; }

    /// <summary>Runs <paramref name="tick"/> every <paramref name="interval"/> on the component's
    /// render context, then re-renders. A tick that throws is skipped; the next one runs.</summary>
    protected void Every(TimeSpan interval, Func<Task> tick)
    {
        var timer = new Timer(_ => InvokeAsync(async () =>
        {
            if (_disposed) return;
            try { await tick(); }
            catch (Exception) when (!_disposed) { /* the next tick tries again */ }
            if (!_disposed) StateHasChanged();
        }), null, interval, interval);
        WhenDisposed(timer.Dispose);
    }

    /// <inheritdoc cref="Every(TimeSpan, Func{Task})"/>
    protected void Every(TimeSpan interval, Action tick) =>
        Every(interval, () => { tick(); return Task.CompletedTask; });

    /// <summary>Re-renders on the component's render context: for host events that fire on
    /// another thread (<c>Infra.ProgressChanged += _ => Refresh();</c>).</summary>
    protected void Refresh(Action? update = null) => InvokeAsync(() =>
    {
        if (_disposed) return;
        update?.Invoke();
        StateHasChanged();
    });

    /// <summary>Runs <paramref name="cleanup"/> when the component is disposed (unsubscribe from events...).</summary>
    protected void WhenDisposed(Action cleanup)
    {
        lock (_cleanups) _cleanups.Add(cleanup);
    }

    /// <summary>
    /// Runs one user action with <see cref="Busy"/> set (re-rendering before and after), and
    /// hands an exception to <paramref name="onError"/> (e.g. a snackbar) instead of throwing.
    /// Returns false when it failed or another action was still running.
    /// </summary>
    protected async Task<bool> RunAsync(Func<Task> action, Action<Exception>? onError = null)
    {
        if (Busy) return false;
        Busy = true;
        StateHasChanged();
        try
        {
            await action();
            return true;
        }
        catch (Exception e) when (onError is not null)
        {
            onError(e);
            return false;
        }
        finally
        {
            Busy = false;
            if (!_disposed) StateHasChanged();
        }
    }

    /// <summary>Override for clean-up of your own; registered clean-ups run first.</summary>
    protected virtual void OnDispose() { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        Action[] cleanups;
        lock (_cleanups) cleanups = [.. _cleanups];
        foreach (var cleanup in cleanups)
        {
            try { cleanup(); } catch (Exception) { /* keep cleaning up */ }
        }
        OnDispose();
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}
