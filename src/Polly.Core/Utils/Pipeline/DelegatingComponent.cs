using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Polly.Utils.Pipeline;

/// <summary>
/// A component that delegates the execution to the next component in the chain.
/// </summary>
internal sealed class DelegatingComponent : PipelineComponent
{
    private readonly PipelineComponent _component;
    private readonly ResilienceStrategy? _strategy;
    private bool _detach;

    public DelegatingComponent(PipelineComponent component)
    {
        _component = component;

        // Non-generic strategies are wrapped in a trivial bridge component. Unwrap them here so that
        // the execution can skip the bridge and its generic virtual method dispatch.
        _strategy = (component as BridgeComponent)?.Strategy;
    }

    public PipelineComponent? Next
    {
        get;
        set
        {
            field = value;

            // Only the built-in strategies are known to consume the result of the callback exactly once. Anything
            // else, including a nested pipeline, could pass it to a custom strategy, so must not be given a pooled one.
            _detach = _component is not BridgeComponentBase { IsBuiltInStrategy: true } && CanReturnPooledTask(value);
        }
    }

    public override ValueTask DisposeAsync() => default;

    // Custom strategies do not use pooled state machines, and never receive a pooled task that they could return.
    private static bool CanReturnPooledTask(PipelineComponent? component) => component switch
    {
        DelegatingComponent delegating => CanReturnPooledTask(delegating._component),
        BridgeComponentBase bridge => bridge.IsBuiltInStrategy,
        _ => true,
    };

    [ExcludeFromCodeCoverage]
    internal override ValueTask<Outcome<TResult>> ExecuteCore<TResult, TState>(
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state) => Execute(callback, context, state);

    /// <summary>
    /// Non-virtual equivalent of <see cref="ExecuteCore{TResult, TState}"/>.
    /// </summary>
    /// <remarks>
    /// Generic virtual method calls are dispatched through a runtime helper and are considerably more
    /// expensive than regular calls. Callers that statically know they are dealing with a
    /// <see cref="DelegatingComponent"/> (the composite root and the previous link in the chain)
    /// use this method to bypass that dispatch.
    /// </remarks>
    [ExcludeFromCodeCoverage]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask<Outcome<TResult>> Execute<TResult, TState>(
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state) =>
#if NET
        RuntimeFeature.IsDynamicCodeSupported ? ExecuteComponent(callback, context, state) : ExecuteComponentAot(callback, context, state);
#else
        ExecuteComponent(callback, context, state);
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask<Outcome<TResult>> ExecuteNext<TResult, TState>(
        PipelineComponent next,
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return Outcome.FromExceptionAsValueTask<TResult>(new OperationCanceledException(context.CancellationToken).TrySetStackTrace());
        }

        // All components except the last one are delegating components, so avoid the
        // generic virtual method dispatch for them by calling the non-virtual method directly.
        if (next is DelegatingComponent delegating)
        {
            return delegating.Execute(callback, context, state);
        }

        // The last component is commonly a bridge to a non-generic strategy, skip the bridge.
        if (next is BridgeComponent bridge)
        {
            return bridge.Strategy.ExecuteCore(callback, context, state);
        }

        // The same applies to a generic strategy that handles the same type of result as the callback.
        if (next is BridgeComponent<TResult> genericBridge)
        {
            return genericBridge.Strategy.ExecuteCore(callback, context, state);
        }

        return next.ExecuteCore(callback, context, state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask<Outcome<TResult>> ExecuteComponent<TResult, TState>(
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state)
    {
        Func<ResilienceContext, (PipelineComponent? Next, Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> Callback, TState State), ValueTask<Outcome<TResult>>> next = _detach
            ? static (context, state) => ExecuteNext(state.Next!, state.Callback, context, state.State).Detach()
            : static (context, state) => ExecuteNext(state.Next!, state.Callback, context, state.State);

        if (_strategy is not null)
        {
            return _strategy.ExecuteCore(next, context, (Next, callback, state));
        }

        // Generic strategies can be unwrapped when they handle the same type of result as the callback.
        if (_component is BridgeComponent<TResult> bridge)
        {
            return bridge.Strategy.ExecuteCore(next, context, (Next, callback, state));
        }

        return _component.ExecuteCore(next, context, (Next, callback, state));
    }

#if NET
    // Custom state object is used to cast the callback and state to prevent infinite
    // generic type recursion warning IL3054 when referenced in a native AoT application.
    // See https://github.com/App-vNext/Polly/issues/1732 for further context.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueTask<Outcome<TResult>> ExecuteComponentAot<TResult, TState>(
        Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>> callback,
        ResilienceContext context,
        TState state) => ExecuteWrapped<TResult, TState>(context, new StateWrapper(Next!, callback, state!));

    private static ValueTask<Outcome<TResult>> ExecuteNextWrapped<TResult, TState>(ResilienceContext context, StateWrapper wrapper)
    {
        // Pass the state on to the next delegating component as-is, so that it is only
        // boxed once for the whole pipeline instead of once for each of its components.
        if (wrapper.Next is DelegatingComponent delegating && !context.CancellationToken.IsCancellationRequested)
        {
            return delegating.ExecuteWrapped<TResult, TState>(context, wrapper with { Next = delegating.Next! });
        }

        var callback = (Func<ResilienceContext, TState, ValueTask<Outcome<TResult>>>)wrapper.Callback;
        var state = (TState)wrapper.State;
        return ExecuteNext(wrapper.Next, callback, context, state);
    }

    private ValueTask<Outcome<TResult>> ExecuteWrapped<TResult, TState>(ResilienceContext context, StateWrapper wrapper)
    {
        Func<ResilienceContext, StateWrapper, ValueTask<Outcome<TResult>>> next = _detach
            ? static (context, wrapper) => ExecuteNextWrapped<TResult, TState>(context, wrapper).Detach()
            : static (context, wrapper) => ExecuteNextWrapped<TResult, TState>(context, wrapper);

        if (_strategy is not null)
        {
            return _strategy.ExecuteCore(next, context, wrapper);
        }

        if (_component is BridgeComponent<TResult> bridge)
        {
            return bridge.Strategy.ExecuteCore(next, context, wrapper);
        }

        return _component.ExecuteCore(next, context, wrapper);
    }

    private readonly record struct StateWrapper(PipelineComponent Next, object Callback, object State);
#endif
}
