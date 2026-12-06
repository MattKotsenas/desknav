using System.Windows.Threading;

using Akka.Actor;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Desknav.App.DesktopRules;
using Desknav.ControlPlane;
using Desknav.ControlPlane.Diagnostics;
using Desknav.UI;

namespace Desknav.App.Tests;

public sealed partial class HostedRuntimeTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task HostRespectsTraceSwitchAndLoggingFilters(bool trace, bool exportLogs)
    {
        using var timeout = CreateTimeout();
        await using var receiver = new DesktopTraceReceiver();
        using (var host = CreateHost(new SingleTargetDiscovery(), new NoOpOverlayRenderer(), trace, receiver, exportLogs))
        {
            await host.StartAsync(timeout.Token);
            var factory = host.Services.GetRequiredService<ILoggerFactory>();
            var runtimeLog = factory.CreateLogger<HostedRuntimeTests>();
            var keyboardLog = factory.CreateLogger<SharpHookKeyboardService>();
            using (DesknavTrace.StartActivation())
            using (DesknavTrace.Start("desknav.hints.point"))
            {
                LogTelemetryProbe(runtimeLog);
                LogKeyProbe(keyboardLog, 65);
            }
            await host.StopAsync(timeout.Token);
        }

        // Disposing the host flushes its configured exporters.
        if (!trace)
        {
            Assert.Equal(0, receiver.RequestCount);
            return;
        }

        if (exportLogs)
            await receiver.AssertReceivedHostTelemetryAsync(timeout.Token);
        else
        {
            await receiver.AssertReceivedTraceAsync(timeout.Token);
            Assert.Equal(0, receiver.LogRequestCount);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hosted runtime telemetry probe")]
    private static partial void LogTelemetryProbe(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Hosted runtime keyboard telemetry probe: {Key}")]
    private static partial void LogKeyProbe(ILogger logger, int key);

    [Fact]
    public async Task LocalShutdownReturnsSuccessfulApplicationExitCode()
    {
        using var timeout = CreateTimeout();
        using var host = CreateHost(
            new SingleTargetDiscovery(),
            new NoOpOverlayRenderer());
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var stop = lifetime.ApplicationStarted.Register(lifetime.StopApplication);

        Assert.Equal(0, await App.RunHostAsync(host).WaitAsync(timeout.Token));
        Assert.True(lifetime.ApplicationStopped.IsCancellationRequested);
    }

    [Fact]
    public async Task FatalOverlayFailureReturnsFailureExitCode()
    {
        using var timeout = CreateTimeout();
        var failure = new InvalidOperationException("Unexpected overlay failure.");
        using var host = CreateHost(
            new SingleTargetDiscovery(),
            new FailingOverlayRenderer(failure));
        var outcome = host.Services.GetRequiredService<RuntimeOutcome>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var openHints = lifetime.ApplicationStarted.Register(() => OpenHints(host));

        Assert.Equal(1, await App.RunHostAsync(host).WaitAsync(timeout.Token));
        Assert.Equal(failure.Message, Assert.IsType<InvalidOperationException>(outcome.Failure).Message);
    }

    [Fact]
    public async Task FatalDiscoveryFailureStopsTheHost()
    {
        using var timeout = CreateTimeout();
        var failure = new InvalidOperationException("Unexpected discovery failure.");
        using var host = CreateHost(
            new FailingTargetDiscovery(failure),
            new NoOpOverlayRenderer());

        await host.StartAsync(timeout.Token);
        OpenHints(host);

        await WaitForShutdownAsync(host, timeout.Token);
        var outcome = host.Services.GetRequiredService<RuntimeOutcome>();
        Assert.Equal(failure.Message, Assert.IsType<InvalidOperationException>(outcome.Failure).Message);
    }

    [Fact]
    public async Task ForcedOverlayStopAttemptsSceneCleanup()
    {
        using var timeout = CreateTimeout();
        var renderer = new BlockingCleanupRenderer();
        using var host = CreateHost(new SingleTargetDiscovery(), renderer);

        try
        {
            await host.StartAsync(timeout.Token);
            OpenHints(host);
            await renderer.Activated.WaitAsync(timeout.Token);
            Assert.False(renderer.DisposalStarted.IsCompleted);

            host.Services.GetRequiredService<ActorSystem>()
                .ActorSelection("/user/runtime/overlay").Tell(Kill.Instance);

            await renderer.DisposalStarted.WaitAsync(timeout.Token);
            renderer.FinishDisposal();
            await WaitForShutdownAsync(host, timeout.Token);
            Assert.NotNull(host.Services.GetRequiredService<RuntimeOutcome>().Failure);
        }
        finally
        {
            renderer.FinishDisposal();
        }
    }

    [Fact]
    public async Task ForcedDiscoveryStopAttemptsOperationCancellation()
    {
        using var timeout = CreateTimeout();
        var discovery = new BlockingTargetDiscovery();
        using var host = CreateHost(discovery, new NoOpOverlayRenderer());

        try
        {
            await host.StartAsync(timeout.Token);
            OpenHints(host);
            await discovery.Started.WaitAsync(timeout.Token);
            Assert.False(discovery.CancellationRequested.IsCompleted);

            host.Services.GetRequiredService<ActorSystem>()
                .ActorSelection("/user/runtime/coordinator/target-discovery").Tell(Kill.Instance);

            await discovery.CancellationRequested.WaitAsync(timeout.Token);
            discovery.FinishDiscovery();
            await WaitForShutdownAsync(host, timeout.Token);
            Assert.NotNull(host.Services.GetRequiredService<RuntimeOutcome>().Failure);
        }
        finally
        {
            discovery.FinishDiscovery();
        }
    }

    [Fact]
    public async Task HostDoesNotWaitForOverlayCleanup()
    {
        using var timeout = CreateTimeout();
        var renderer = new BlockingCleanupRenderer();
        using var host = CreateHost(new SingleTargetDiscovery(), renderer);

        try
        {
            await host.StartAsync(timeout.Token);
            OpenHints(host);
            await renderer.Activated.WaitAsync(timeout.Token);
            Assert.False(renderer.DisposalStarted.IsCompleted);

            await RequestCleanShutdownAsync(host, timeout.Token);
            await renderer.DisposalStarted.WaitAsync(timeout.Token);
        }
        finally
        {
            renderer.FinishDisposal();
        }
    }

    [Fact]
    public async Task HostDoesNotWaitForDiscoveryToUnwind()
    {
        using var timeout = CreateTimeout();
        var discovery = new BlockingTargetDiscovery();
        using var host = CreateHost(discovery, new NoOpOverlayRenderer());

        try
        {
            await host.StartAsync(timeout.Token);
            OpenHints(host);
            await discovery.Started.WaitAsync(timeout.Token);
            Assert.False(discovery.CancellationRequested.IsCompleted);

            await RequestCleanShutdownAsync(host, timeout.Token);
            await discovery.CancellationRequested.WaitAsync(timeout.Token);
        }
        finally
        {
            discovery.FinishDiscovery();
        }
    }

    [Fact]
    public async Task HostDoesNotWaitForActivationCleanup()
    {
        using var timeout = CreateTimeout();
        var renderer = new BlockingActivationRenderer();
        using var host = CreateHost(new SingleTargetDiscovery(), renderer);

        try
        {
            await host.StartAsync(timeout.Token);
            OpenHints(host);
            await renderer.ActivationStarted.WaitAsync(timeout.Token);

            await RequestCleanShutdownAsync(host, timeout.Token);
            Assert.False(renderer.DisposalStarted.IsCompleted);
            renderer.FinishActivation();
            await renderer.DisposalStarted.WaitAsync(timeout.Token);
        }
        finally
        {
            renderer.FinishActivation();
        }
    }

    private static IHost CreateHost(
        ITargetDiscovery discovery,
        IOverlayRenderer renderer,
        bool trace = false,
        DesktopTraceReceiver? receiver = null,
        bool exportLogs = true) =>
        DesknavRuntime.CreateHostBuilder(trace ? ["--trace"] : [], Dispatcher.CurrentDispatcher)
            .ConfigureAppConfiguration((_, configuration) => receiver?.Configure(configuration, exportLogs))
            .ConfigureServices(
                (_, services) =>
                {
                    foreach (var descriptor in services.Where(descriptor =>
                                 descriptor.ServiceType == typeof(IHostedService)
                                 && (descriptor.ImplementationType == typeof(SharpHookKeyboardService)
                                     || descriptor.ImplementationType == typeof(KomorebiWindowRules))).ToArray())
                    {
                        services.Remove(descriptor);
                    }

                    // The border worker restores Komorebi colours on startup even without input.
                    services.Replace(ServiceDescriptor.Singleton<KomorebiClient>(
                        new WindowModeBorderTests.RecordingClient()));
                    services.Replace(ServiceDescriptor.Singleton(discovery));
                    services.Replace(ServiceDescriptor.Singleton(renderer));
                })
            .Build();

    private static void OpenHints(IHost host)
    {
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);

        host.Services.GetRequiredService<ActorSystem>()
            .ActorSelection("/user/runtime")
            .Tell(new KeyboardCommand.OpenHints(TargetDiscoveryRequestId.New()));
    }

    private static Task WaitForShutdownAsync(IHost host, CancellationToken cancellationToken) =>
        // Keep the watchdog from requesting the shutdown this test is waiting for.
        host.WaitForShutdownAsync(CancellationToken.None).WaitAsync(cancellationToken);

    private static async Task RequestCleanShutdownAsync(IHost host, CancellationToken cancellationToken)
    {
        var shutdown = WaitForShutdownAsync(host, cancellationToken);
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
        Assert.Null(host.Services.GetRequiredService<RuntimeOutcome>().Failure);
    }

    private static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private sealed class SingleTargetDiscovery : ITargetDiscovery
    {
        public Task<TargetDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult<TargetDiscoveryResult>(new TargetDiscoveryResult.Succeeded(
                [new DesktopTarget(TargetId.New(), new PhysicalRect(10, 20, 31, 41))]));
    }

    private sealed class FailingTargetDiscovery(Exception failure) : ITargetDiscovery
    {
        public Task<TargetDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromException<TargetDiscoveryResult>(failure);
    }

    private class NoOpOverlayRenderer : IOverlayRenderer
    {
        public Task<IPreparedScene> PrepareAsync(
            TargetPresentation presentation,
            CancellationToken cancellationToken) =>
            Task.FromResult<IPreparedScene>(new PreparedScene());

        public virtual Task ActivateAsync(IPreparedScene scene) => Task.CompletedTask;
    }

    private sealed class FailingOverlayRenderer(Exception failure) : NoOpOverlayRenderer
    {
        public override Task ActivateAsync(IPreparedScene scene) => Task.FromException(failure);
    }

    private sealed class PreparedScene : IPreparedScene
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingCleanupRenderer : IOverlayRenderer
    {
        private readonly TaskCompletionSource _activated =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposalStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finishDisposal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Activated => _activated.Task;

        public Task DisposalStarted => _disposalStarted.Task;

        public Task<IPreparedScene> PrepareAsync(
            TargetPresentation presentation,
            CancellationToken cancellationToken) =>
            Task.FromResult<IPreparedScene>(
                new BlockingPreparedScene(
                    _disposalStarted,
                    _finishDisposal));

        public Task ActivateAsync(IPreparedScene scene)
        {
            _activated.TrySetResult();
            return Task.CompletedTask;
        }

        public void FinishDisposal() =>
            _finishDisposal.TrySetResult();
    }

    private sealed class BlockingPreparedScene(
        TaskCompletionSource disposalStarted,
        TaskCompletionSource finishDisposal)
        : IPreparedScene
    {
        public async ValueTask DisposeAsync()
        {
            disposalStarted.TrySetResult();
            await finishDisposal.Task;
        }
    }

    private sealed class BlockingActivationRenderer : IOverlayRenderer
    {
        private readonly TaskCompletionSource _activationStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finishActivation =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposalStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ActivationStarted => _activationStarted.Task;

        public Task DisposalStarted => _disposalStarted.Task;

        public Task<IPreparedScene> PrepareAsync(
            TargetPresentation presentation,
            CancellationToken cancellationToken) =>
            Task.FromResult<IPreparedScene>(
                new SignalingPreparedScene(_disposalStarted));

        public async Task ActivateAsync(IPreparedScene scene)
        {
            _activationStarted.TrySetResult();
            await _finishActivation.Task;
        }

        public void FinishActivation() =>
            _finishActivation.TrySetResult();
    }

    private sealed class SignalingPreparedScene(
        TaskCompletionSource disposalStarted)
        : IPreparedScene
    {
        public ValueTask DisposeAsync()
        {
            disposalStarted.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingTargetDiscovery : ITargetDiscovery
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancellationRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finishDiscovery =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task CancellationRequested =>
            _cancellationRequested.Task;

        public async Task<TargetDiscoveryResult> DiscoverAsync(
            CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(
                () => _cancellationRequested.TrySetResult());
            _started.TrySetResult();
            await _finishDiscovery.Task;
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                "Discovery completed without cancellation.");
        }

        public void FinishDiscovery() =>
            _finishDiscovery.TrySetResult();
    }
}
