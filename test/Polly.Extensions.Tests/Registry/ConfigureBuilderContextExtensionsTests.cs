using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ReturnsExtensions;
using Polly.Registry;

namespace Polly.Extensions.Tests.Registry;

public class ConfigureBuilderContextExtensionsTests
{
    [Fact]
    public async Task ConfigureReloads_NullArguments_Throws()
    {
        await using var registry = new ResiliencePipelineRegistry<string>();
        registry.GetOrAddPipeline("pipeline", (_, builderContext) =>
        {
            ConfigureBuilderContext<string> nullContext = null!;
            IOptionsMonitor<Options> nullMonitor = null!;

            var monitor = Substitute.For<IOptionsMonitor<Options>>();

            Assert.Throws<ArgumentNullException>("context", () => nullContext.EnableReloads(monitor));
            Assert.Throws<ArgumentNullException>("optionsMonitor", () => builderContext.EnableReloads(nullMonitor));
        });
    }

    [Fact]
    public async Task ConfigureReloads_MonitorRegistrationReturnsNull_DoesNotThrow()
    {
        var monitor = Substitute.For<IOptionsMonitor<Options>>();
        monitor.OnChange(default!)!.ReturnsNullForAnyArgs();

        var listener = new FakeTelemetryListener();
        var registry = new ResiliencePipelineRegistry<string>();
        var pipeline = registry.GetOrAddPipeline("pipeline", (builder, context) =>
        {
            builder.TelemetryListener = listener;
            builder.AddConcurrencyLimiter(1);
            context.EnableReloads(monitor);
        });

        await registry.DisposeAsync();

        listener.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task EnableReloads_ChangeNotifiedAfterPipelineReloaded_DoesNotThrow()
    {
        // OptionsMonitor<T> invokes a snapshot of its change listeners, and notifications from different
        // change token sources can run concurrently. A listener can therefore be invoked after an earlier
        // notification has already reloaded the pipeline and disposed of that listener's reload token source.
        var listeners = new List<Action<Options, string?>>();
        var monitor = Substitute.For<IOptionsMonitor<Options>>();
        monitor.OnChange(Arg.Do<Action<Options, string?>>(listeners.Add)).Returns(Substitute.For<IDisposable>());

        await using var registry = new ResiliencePipelineRegistry<string>();
        registry.GetOrAddPipeline("pipeline", (builder, context) =>
        {
            builder.AddTimeout(TimeSpan.FromSeconds(10));
            context.EnableReloads(monitor);
        });

        listeners.Count.ShouldBe(1);
        var staleListener = listeners[0];

        // Reloads the pipeline, disposing of the original pipeline and its reload token source
        staleListener(new Options(), string.Empty);
        listeners.Count.ShouldBe(2);

        Should.NotThrow(() => staleListener(new Options(), string.Empty));
    }

#pragma warning disable S2094 // Classes should not be empty
    public class Options;
#pragma warning restore S2094 // Classes should not be empty
}
