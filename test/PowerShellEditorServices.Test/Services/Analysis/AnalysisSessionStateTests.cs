// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerShell.EditorServices.Hosting;
using Microsoft.PowerShell.EditorServices.Server;
using Microsoft.PowerShell.EditorServices.Services;
using Microsoft.PowerShell.EditorServices.Services.Analysis;
using Microsoft.PowerShell.EditorServices.Services.Configuration;
using Microsoft.PowerShell.EditorServices.Services.TextDocument;
using Microsoft.PowerShell.EditorServices.Test;
using Xunit;

namespace PowerShellEditorServices.Test.Services.Analysis
{
    [Trait("Category", "PSScriptAnalyzer")]
    public class AnalysisSessionStateTests
    {
        // PSUseApprovedVerbs is one of the default rules, so this script always gets one marker.
        private const string ScriptWithUnapprovedVerb = "function Do-Work {}";

        private static AnalysisService CreateAnalysisService(InitialSessionState startupSessionState, ConfigurationService configurationService = null) => new(
            NullLoggerFactory.Instance,
            languageServer: null,
            configurationService,
            workspaceService: new WorkspaceService(NullLoggerFactory.Instance),
            new HostStartupInfo(
                name: "",
                profileId: "",
                version: null,
                psHost: null,
                profilePaths: null,
                featureFlags: null,
                additionalModules: null,
                initialSessionState: startupSessionState,
                logPath: null,
                logLevel: 0,
                consoleReplEnabled: false,
                useNullPSHostUI: true,
                usesLegacyReadLine: false,
                bundledModulePath: PsesHostFactory.BundledModulePath));

        private static RunspacePool OpenPool(InitialSessionState sessionState)
        {
            RunspacePool pool = RunspaceFactory.CreateRunspacePool(sessionState);
            pool.Open();
            return pool;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PipeFailureSignalsEndAndLogsOriginalException(bool disposed)
        {
            RecordingLogger logger = new();
            using EndOfInputSignalingStream input = new(disposed ? new MemoryStream() : new BrokenPipe(), logger);
            byte[] buffer = new byte[1];
            Exception failure;
            if (disposed)
            {
                input.Dispose();
                failure = Assert.Throws<ObjectDisposedException>(() => input.Read(buffer, 0, 1));
            }
            else
            {
                failure = await Assert.ThrowsAsync<IOException>(() => input.ReadAsync(buffer, 0, 1, CancellationToken.None));
            }

            Assert.True(input.Ended.IsCompleted);
            Assert.True(logger.Warning.Task.IsCompleted);
            Assert.Same(failure, await logger.Warning.Task);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SessionEndClosesLookupPoolAndTriggersShutdown(bool exitFaults)
        {
            using AnalysisService analysis = CreateAnalysisService(InitialSessionState.CreateDefault2());
            analysis.CommandLookupPoolFactory = (_, state) => OpenPool(state);
            RunspacePool pool = analysis.AnalysisEngine._commandLookupPool;
            using EndOfInputSignalingStream input = new(new MemoryStream(), NullLogger.Instance);
            TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool triggered = false;
            Task shutdown = PsesLanguageServer.WaitForSessionEndAsync(
                exit.Task, input, () => exit.SetResult(true), analysis.Dispose, () => triggered = true);

            if (exitFaults)
            {
                IOException failure = new();
                exit.SetException(failure);
                Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => shutdown));
            }
            else
            {
                byte[] buffer = new byte[1];
                await input.ReadAsync(buffer, 0, 0, CancellationToken.None);
                Assert.False(input.Ended.IsCompleted);
                Assert.Equal(0, await input.ReadAsync(buffer, 0, 1, CancellationToken.None));
                Assert.Same(shutdown, await Task.WhenAny(shutdown, Task.Delay(5000)));
                await shutdown;
                Assert.True(exit.Task.IsCompleted);
            }

            Assert.Equal(RunspacePoolState.Closed, pool.RunspacePoolStateInfo.State);
            Assert.True(triggered);
        }

        [Fact]
        public async Task AnalysisLeavesTheStartupStateWithoutPSScriptAnalyzer()
        {
            InitialSessionState startupSessionState = InitialSessionState.CreateDefault2();
            using AnalysisService analysisService = CreateAnalysisService(startupSessionState);

            ScriptFileMarker[] markers = await analysisService.AnalysisEngine.AnalyzeScriptAsync(ScriptWithUnapprovedVerb);
            Assert.Contains(markers, marker => marker.RuleName == "PSUseApprovedVerbs");

            // The host builds its runspaces from the same state object, also after analysis has started.
            using Runspace runspace = RunspaceFactory.CreateRunspace(startupSessionState);
            runspace.Open();
            using PowerShell pwsh = PowerShell.Create(runspace);
            pwsh.AddCommand("Get-Module").AddParameter("Name", "PSScriptAnalyzer");
            Assert.Empty(pwsh.Invoke());
        }

        [Fact]
        public async Task CommandLookupPoolFailureLeavesAnalysisRunning()
        {
            using AnalysisService analysisService = CreateAnalysisService(InitialSessionState.CreateDefault2());
            analysisService.CommandLookupPoolFactory = (_, _) => throw new InvalidOperationException("The lookup pool failed to open.");

            PssaCmdletAnalysisEngine engine = analysisService.AnalysisEngine;

            Assert.Null(engine._commandLookupPool);
            ScriptFileMarker[] markers = await engine.AnalyzeScriptAsync(ScriptWithUnapprovedVerb);
            Assert.Contains(markers, marker => marker.RuleName == "PSUseApprovedVerbs");
        }

        [Fact]
        public void AnEngineFirstBuiltAfterDisposeHasItsLookupPoolClosed()
        {
            AnalysisService analysisService = CreateAnalysisService(InitialSessionState.CreateDefault2());
            analysisService.CommandLookupPoolFactory = (_, startupSessionState) => OpenPool(startupSessionState);

            // A pending analysis can still build the engine after the session has closed.
            analysisService.Dispose();
            RunspacePool lookupPool = analysisService.AnalysisEngine._commandLookupPool;

            Assert.Equal(RunspacePoolState.Closed, lookupPool.RunspacePoolStateInfo.State);
        }

        [Fact]
        public async Task AnEngineThatFinishesBuildingDuringDisposeHasItsLookupPoolClosed()
        {
            AnalysisService analysisService = CreateAnalysisService(InitialSessionState.CreateDefault2());
            using ManualResetEventSlim building = new();
            using ManualResetEventSlim release = new();
            analysisService.CommandLookupPoolFactory = (_, startupSessionState) =>
            {
                building.Set();
                release.Wait();
                return OpenPool(startupSessionState);
            };

            Task<PssaCmdletAnalysisEngine> build = Task.Run(() => analysisService.AnalysisEngine);
            Assert.True(building.Wait(TimeSpan.FromSeconds(30)), "The engine did not start building");
            analysisService.Dispose();
            release.Set();
            RunspacePool lookupPool = (await build)._commandLookupPool;

            Assert.Equal(RunspacePoolState.Closed, lookupPool.RunspacePoolStateInfo.State);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task OnlyDisposalStopsDiagnosticsAfterTheDelay(bool dispose)
        {
            using AnalysisService service = CreateAnalysisService(InitialSessionState.CreateDefault2());
            using CancellationTokenSource source = new();
            ScriptFile file = ScriptFile.Create(new Uri("file:///running.ps1"), ScriptWithUnapprovedVerb, new Version("7.0"));
            bool started = false;
            service.CommandLookupPoolFactory = (_, _) =>
            {
                // The delay has elapsed. Disposal closes the new engine before Invoke,
                // while cancellation alone allows Invoke to return real diagnostics.
                started = true;
                if (dispose)
                {
                    service.Dispose();
                }
                else
                {
                    source.Cancel();
                }

                return null;
            };

            await service.DelayThenInvokeDiagnosticsAsync(new[] { file }, source.Token);

            Assert.True(started);
            if (dispose)
            {
                Assert.Empty(file.DiagnosticMarkers);
            }
            else
            {
                Assert.Contains(file.DiagnosticMarkers, marker => marker.Source == "PSScriptAnalyzer");
            }

            // Even an empty publication creates a corrections entry.
            var corrections = (System.Collections.IDictionary)typeof(AnalysisService).GetField(
                "_mostRecentCorrectionsByFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service);
            Assert.Equal(!dispose, corrections.Contains(file));
        }

        [Fact]
        public async Task DiagnosticsStillRunForFilesWhoseDelayANewerRequestCancelled()
        {
            using AnalysisService service = CreateAnalysisService(InitialSessionState.CreateDefault2(), new ConfigurationService());
            ScriptFile fileA = ScriptFile.Create(new Uri("file:///a.ps1"), ScriptWithUnapprovedVerb, new Version("7.0"));
            ScriptFile fileB = ScriptFile.Create(new Uri("file:///b.ps1"), ScriptWithUnapprovedVerb, new Version("7.0"));

            // Typing in A, then opening B inside the 750 ms delay, cancels A's pending run.
            service.StartScriptDiagnostics(new[] { fileA });
            service.StartScriptDiagnostics(new[] { fileB });

            // The files are analyzed in request order, so A is done before B has markers.
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (!fileB.DiagnosticMarkers.Exists(marker => marker.Source == "PSScriptAnalyzer") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.Contains(fileB.DiagnosticMarkers, marker => marker.RuleName == "PSUseApprovedVerbs");
            Assert.Contains(fileA.DiagnosticMarkers, marker => marker.RuleName == "PSUseApprovedVerbs");
        }

        [Fact]
        public async Task DisposeCancelsPendingDiagnosticsBeforeClosingTheLookupPool()
        {
            using AnalysisService service = CreateAnalysisService(InitialSessionState.CreateDefault2());
            service.CommandLookupPoolFactory = (_, state) => OpenPool(state);
            RunspacePool pool = service.AnalysisEngine._commandLookupPool;

            // Enter the delay synchronously so disposal cannot race Task.Run startup.
            using CancellationTokenSource source = new();
            typeof(AnalysisService).GetField("_diagnosticsCancellationTokenSource",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(service, source);
            ScriptFile file = ScriptFile.Create(new Uri("file:///pending.ps1"), ScriptWithUnapprovedVerb, new Version("7.0"));
            Task pending = service.DelayThenInvokeDiagnosticsAsync(new[] { file }, source.Token);
            Assert.False(pending.IsCompleted);
            RunspacePoolState? stateAtCancellation = null;
            using CancellationTokenRegistration registration = source.Token.Register(
                () => stateAtCancellation = pool.RunspacePoolStateInfo.State);

            service.Dispose();
            await pending;

            Assert.Equal(RunspacePoolState.Opened, stateAtCancellation);
            Assert.Equal(RunspacePoolState.Closed, pool.RunspacePoolStateInfo.State);
            Assert.Empty(file.DiagnosticMarkers);
        }

        [Fact]
        public void DisposeClosesTheLookupPoolAfterASettingsChangeWithNoAnalysis()
        {
            AnalysisService analysisService = CreateAnalysisService(InitialSessionState.CreateDefault2());
            analysisService.CommandLookupPoolFactory = (_, startupSessionState) => OpenPool(startupSessionState);
            RunspacePool lookupPool = analysisService.AnalysisEngine._commandLookupPool;
            Assert.Equal(RunspacePoolState.Opened, lookupPool.RunspacePoolStateInfo.State);

            // The change replaces the engine with one that is only created on its first use.
            analysisService.OnConfigurationUpdated(null, new LanguageServerSettings());
            analysisService.Dispose();

            Assert.Equal(RunspacePoolState.Closed, lookupPool.RunspacePoolStateInfo.State);
        }

        private sealed class RecordingLogger : ILogger<PsesLanguageServer>
        {
            public TaskCompletionSource<Exception> Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public IDisposable BeginScope<TState>(TState state) => throw new NotSupportedException();
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    Warning.TrySetResult(exception);
                }
            }
        }

        private sealed class BrokenPipe : MemoryStream
        {
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => Task.FromException<int>(new IOException());
        }
    }
}
