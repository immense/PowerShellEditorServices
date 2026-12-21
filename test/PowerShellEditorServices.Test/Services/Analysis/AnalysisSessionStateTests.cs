// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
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
            using ControlledAnalysisService service = CreateControlled();
            HeldDelays delays = new();
            service.Delay = delays.Hold;
            ScriptFile fileA = ScriptFile.Create(new Uri("file:///a.ps1"), "a", new Version("7.0"));
            ScriptFile fileB = ScriptFile.Create(new Uri("file:///b.ps1"), "b", new Version("7.0"));

            // A's run stays in its delay until the next request cancels it, and cannot publish by itself.
            service.StartScriptDiagnostics(new[] { fileA });
            TaskCompletionSource<bool> delayOfA = delays.Next();
            service.StartScriptDiagnostics(new[] { fileB });
            TaskCompletionSource<bool> delayOfB = delays.Next();
            Assert.True(delayOfA.Task.IsCanceled);
            delayOfB.SetResult(true);

            await Completed(service.WhenPublished(published => published.Any(p => p.Text == "a") && published.Any(p => p.Text == "b")));
        }

        [Fact]
        public async Task AnOlderRunNeverPublishesOverANewerResult()
        {
            using ControlledAnalysisService service = CreateControlled();
            SetDelay(service, 0);
            TaskCompletionSource<bool> oldAnalysisStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> finishOldAnalysis = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Analyze = async text =>
            {
                if (text == "old")
                {
                    oldAnalysisStarted.SetResult(true);
                    await finishOldAnalysis.Task;
                }

                return Markers(text);
            };
            ScriptFile file = ScriptFile.Create(new Uri("file:///a.ps1"), "old", new Version("7.0"));

            // The first run is past its delay and still analyzing when the edit arrives.
            service.StartScriptDiagnostics(new[] { file });
            Task oldRun = PublishTask(service, file);
            await Completed(oldAnalysisStarted.Task);
            file.ApplyChange(new FileChange { InsertString = "new", IsReload = true });
            service.StartScriptDiagnostics(new[] { file });
            await Completed(service.WhenPublished(published => published.Any(p => p.Text == "new")));

            finishOldAnalysis.SetResult(true);
            await Completed(oldRun);

            Assert.Equal("new", service.Snapshot().Last().Text);
            Assert.Equal("new", Assert.Single(file.DiagnosticMarkers.Where(marker => marker.Source == "PSScriptAnalyzer")).Message);
        }

        [Fact]
        public async Task ClosingAFileCancelsItsPendingAnalysisEvenWhenAnotherFileOpens()
        {
            using ControlledAnalysisService service = CreateControlled();
            HeldDelays delays = new();
            service.Delay = delays.Hold;
            ScriptFile fileA = ScriptFile.Create(new Uri("file:///a.ps1"), "a", new Version("7.0"));
            ScriptFile fileB = ScriptFile.Create(new Uri("file:///b.ps1"), "b", new Version("7.0"));

            // A is typed in, then closed and B is opened, all inside A's delay.
            service.StartScriptDiagnostics(new[] { fileA });
            _ = delays.Next();
            service.ClearMarkers(fileA);
            service.StartScriptDiagnostics(new[] { fileB });
            delays.Next().SetResult(true);
            await Completed(service.WhenPublished(published => published.Any(p => p.Text == "b")));

            // A would have been analyzed before B.
            Assert.DoesNotContain("a", service.Analyzed);
            Assert.DoesNotContain(service.Snapshot(), p => p.Text == "a");
        }

        [Fact]
        public async Task ClosingAFileDiscardsAResultThatIsStillBeingComputed()
        {
            using ControlledAnalysisService service = CreateControlled();
            SetDelay(service, 0);
            TaskCompletionSource<bool> analysisStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> finishAnalysis = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Analyze = async text =>
            {
                analysisStarted.SetResult(true);
                await finishAnalysis.Task;
                return Markers(text);
            };
            ScriptFile file = ScriptFile.Create(new Uri("file:///a.ps1"), "a", new Version("7.0"));

            service.StartScriptDiagnostics(new[] { file });
            Task run = PublishTask(service, file);
            await Completed(analysisStarted.Task);
            service.ClearMarkers(file);
            finishAnalysis.SetResult(true);
            await Completed(run);

            Assert.Empty(service.Snapshot().Last().Messages);
        }

        [Fact]
        public async Task ConfigurationRefreshAnalyzesOpenFilesAgainAndKeepsTheirProblemsUntilThen()
        {
            ConfigurationService configuration = new();
            WorkspaceService workspace = new(NullLoggerFactory.Instance);
            using ControlledAnalysisService service = CreateControlled(configuration, workspace);
            SetDelay(service, 0);
            _ = service.AnalysisEngine;
            ScriptFile open = workspace.GetFileBuffer(new Uri("file:///open.ps1"), "open");
            open.IsOpen = true;
            // A workspace file the user never opened is not analyzed.
            _ = workspace.GetFileBuffer(new Uri("file:///other.ps1"), "other");
            service.StartScriptDiagnostics(new[] { open });
            await Completed(service.WhenPublished(published => published.Any(p => p.Text == "open")));
            int publishedBefore = service.Snapshot().Count;

            // The settings are the same: a settings file may have been edited in place.
            service.OnConfigurationUpdated(null, configuration.CurrentSettings);

            await Completed(service.WhenPublished(published => published.Skip(publishedBefore).Any(p => p.Text == "open")));
            Assert.DoesNotContain(service.Snapshot().Skip(publishedBefore), p => p.Messages.Length == 0);
            Assert.DoesNotContain("other", service.Analyzed);
        }

        [Fact]
        public void ASettingsChangeBeforeTheEngineIsRebuiltIsNotLost()
        {
            ConfigurationService configuration = new();
            using ControlledAnalysisService service = CreateControlled(configuration);
            _ = service.AnalysisEngine;
            string firstFile = Path.GetTempFileName();
            string secondFile = Path.GetTempFileName();
            File.WriteAllText(firstFile, "@{}");
            File.WriteAllText(secondFile, "@{}");
            try
            {
                configuration.CurrentSettings.ScriptAnalysis.SettingsPath = firstFile;
                service.OnConfigurationUpdated(null, configuration.CurrentSettings);

                // The engine has not been rebuilt yet when the settings change again.
                configuration.CurrentSettings.ScriptAnalysis.SettingsPath = secondFile;
                service.OnConfigurationUpdated(null, configuration.CurrentSettings);

                Assert.Equal(secondFile, service.AnalysisEngine._settingsParameter);
            }
            finally
            {
                File.Delete(firstFile);
                File.Delete(secondFile);
            }
        }

        [Fact]
        public void ConfigurationRefreshLeavesAFileThatClosedWhileItWaitedForTheLock()
        {
            ConfigurationService configuration = new();
            WorkspaceService workspace = new(NullLoggerFactory.Instance);
            using ControlledAnalysisService service = CreateControlled(configuration, workspace);
            _ = service.AnalysisEngine;
            ScriptFile file = workspace.GetFileBuffer(new Uri("file:///a.ps1"), "a");
            file.IsOpen = true;
            object diagnosticsLock = typeof(AnalysisService).GetField("_pendingDiagnosticsLock",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service);

            Thread refresh = new(() => service.OnConfigurationUpdated(null, configuration.CurrentSettings));
            lock (diagnosticsLock)
            {
                refresh.Start();
                SpinWait.SpinUntil(() => (refresh.ThreadState & (System.Threading.ThreadState.Stopped | System.Threading.ThreadState.WaitSleepJoin)) != 0);

                // The refresh has looked at the open files and now waits for the lock; the file closes meanwhile.
                file.IsOpen = false;
                service.ClearMarkers(file);
            }

            refresh.Join();

            Assert.Equal(default, OwningRun(service, file));
        }

        [Fact]
        public async Task CorrectionsWaitForTheNewestRunWhenTheAwaitedOneLosesTheFile()
        {
            WorkspaceService workspace = new(NullLoggerFactory.Instance);
            using ControlledAnalysisService service = CreateControlled(new ConfigurationService(), workspace);
            HeldDelays delays = new();
            service.Delay = delays.Hold;
            TaskCompletionSource<bool> finishOldAnalysis = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Analyze = async text =>
            {
                if (text == "old")
                {
                    await finishOldAnalysis.Task;
                }

                return Markers(text, withCorrection: true);
            };
            ScriptFile file = workspace.GetFileBuffer(new Uri("file:///a.ps1"), "old");

            service.StartScriptDiagnostics(new[] { file });
            Task oldRun = PublishTask(service, file);
            delays.Next().SetResult(true);
            Task<IReadOnlyDictionary<string, IEnumerable<MarkerCorrection>>> request = service.GetMostRecentCodeActionsForFileAsync(file.DocumentUri);

            // A newer request takes the file over while the old run is still analyzing.
            file.ApplyChange(new FileChange { InsertString = "new", IsReload = true });
            service.StartScriptDiagnostics(new[] { file });
            TaskCompletionSource<bool> delayOfNew = delays.Next();
            finishOldAnalysis.SetResult(true);
            await Completed(oldRun);

            // The old run dropped its result, so the request has to keep waiting for the new run.
            Assert.NotSame(request, await Task.WhenAny(request, Task.Delay(500)));
            delayOfNew.SetResult(true);
            IReadOnlyDictionary<string, IEnumerable<MarkerCorrection>> corrections = await request;

            Assert.Single(corrections);
        }

        [Fact]
        public async Task CorrectionsWaitForTheNewestRunWhenTheAwaitedOneIsCancelledInItsDelay()
        {
            WorkspaceService workspace = new(NullLoggerFactory.Instance);
            using ControlledAnalysisService service = CreateControlled(new ConfigurationService(), workspace);
            service.Analyze = text => Task.FromResult(Markers(text, withCorrection: true));
            TaskCompletionSource<bool> inDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Delay = token =>
            {
                // Ends inside the cancellation, where Task.Delay may only end shortly after it.
                TaskCompletionSource<bool> delay = new();
                token.Register(() => delay.TrySetCanceled(token));
                inDelay.TrySetResult(true);
                return delay.Task;
            };
            ScriptFile file = workspace.GetFileBuffer(new Uri("file:///a.ps1"), "text");

            service.StartScriptDiagnostics(new[] { file });
            await Completed(inDelay.Task);
            Task<IReadOnlyDictionary<string, IEnumerable<MarkerCorrection>>> request = service.GetMostRecentCodeActionsForFileAsync(file.DocumentUri);
            TaskCompletionSource<bool> delayOfNew = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Delay = _ => delayOfNew.Task;

            // Cancelling the first run resumes the request, which has to go on waiting for this run.
            // Off the test's synchronization context it resumes inside the cancellation itself.
            await Task.Run(() => service.StartScriptDiagnostics(new[] { file }));

            Assert.NotSame(request, await Task.WhenAny(request, Task.Delay(500)));
            delayOfNew.SetResult(true);
            await Completed(request);
            Assert.Single(await request);
        }

        [Fact]
        public void ConcurrentRequestsLeaveEveryFilesCorrectionsWaitOnTheSameNewestRun()
        {
            using ControlledAnalysisService service = CreateControlled();
            SetDelay(service, 0);
            service.Analyze = _ => Task.FromResult(Array.Empty<ScriptFileMarker>());
            ScriptFile[] files = Enumerable.Range(0, 100)
                .Select(i => ScriptFile.Create(new Uri($"file:///{i}.ps1"), "a", new Version("7.0")))
                .ToArray();

            for (int round = 0; round < 150; round++)
            {
                // Requests for the same files race, walking them in opposite directions so that
                // recording their runs crosses over in the middle.
                ScriptFile[] backwards = Enumerable.Reverse(files).ToArray();
                using Barrier start = new(4);
                Thread[] requests = new[] { files, backwards, files, backwards }.Select(requested => new Thread(() =>
                {
                    start.SignalAndWait();
                    service.StartScriptDiagnostics(requested);
                })).ToArray();
                foreach (Thread request in requests)
                {
                    request.Start();
                }

                foreach (Thread request in requests)
                {
                    request.Join();
                }

                // A code action request waits on this task, so it has to be the newest run's for every file.
                Assert.Single(files.Select(file => PublishTask(service, file)).Distinct());
                CancellationToken newest = ((CancellationTokenSource)typeof(AnalysisService).GetField("_diagnosticsCancellationTokenSource",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service)).Token;
                Assert.All(files, file => Assert.Equal(newest, OwningRun(service, file)));
            }
        }

        [Fact]
        public void DisposeCancelsUnderTheSameLockAsRequests()
        {
            using ControlledAnalysisService service = CreateControlled();
            using CancellationTokenSource source = new();
            typeof(AnalysisService).GetField("_diagnosticsCancellationTokenSource",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).SetValue(service, source);
            object diagnosticsLock = typeof(AnalysisService).GetField("_pendingDiagnosticsLock",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service);

            Thread dispose = new(service.Dispose);
            lock (diagnosticsLock)
            {
                dispose.Start();
                SpinWait.SpinUntil(() => (dispose.ThreadState & (System.Threading.ThreadState.Stopped | System.Threading.ThreadState.WaitSleepJoin)) != 0);

                // A request that holds the lock may be between taking over and using its own source.
                Assert.False(source.IsCancellationRequested);
            }

            dispose.Join();
            Assert.True(source.IsCancellationRequested);
        }

        [Fact]
        public void ConcurrentRequestsDoNotUseACancellationSourceANewerRequestDisposed()
        {
            using ControlledAnalysisService service = CreateControlled();
            SetDelay(service, Timeout.Infinite);
            const int Threads = 4;
            using Barrier start = new(Threads);
            List<Exception> failures = new();
            Thread[] threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
            {
                ScriptFile file = ScriptFile.Create(new Uri($"file:///{i}.ps1"), "a", new Version("7.0"));
                start.SignalAndWait();
                try
                {
                    for (int n = 0; n < 5000; n++)
                    {
                        service.StartScriptDiagnostics(new[] { file });
                    }
                }
                catch (Exception e)
                {
                    lock (failures)
                    {
                        failures.Add(e);
                    }
                }
            })).ToArray();

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Assert.Empty(failures);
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

        private sealed class DiagnosticsPublication
        {
            public DiagnosticsPublication(DocumentUri uri, string[] messages)
            {
                Uri = uri;
                Messages = messages;
            }

            public DocumentUri Uri { get; }

            public string[] Messages { get; }

            // The text the fake analysis echoed back as its only problem.
            public string Text => Messages.SingleOrDefault();
        }

        // An analysis service whose analysis and publication the test controls.
        private sealed class ControlledAnalysisService : AnalysisService
        {
            private readonly object _gate = new();
            private readonly List<DiagnosticsPublication> _published = new();
            private readonly List<KeyValuePair<Func<List<DiagnosticsPublication>, bool>, TaskCompletionSource<bool>>> _waiters = new();
            private readonly List<string> _analyzed = new();

            public ControlledAnalysisService(ConfigurationService configuration, WorkspaceService workspace)
                : base(
                    NullLoggerFactory.Instance,
                    languageServer: null,
                    configuration,
                    workspace,
                    new HostStartupInfo(
                        name: "",
                        profileId: "",
                        version: null,
                        psHost: null,
                        profilePaths: null,
                        featureFlags: null,
                        additionalModules: null,
                        initialSessionState: InitialSessionState.CreateDefault2(),
                        logPath: null,
                        logLevel: 0,
                        consoleReplEnabled: false,
                        useNullPSHostUI: true,
                        usesLegacyReadLine: false,
                        bundledModulePath: PsesHostFactory.BundledModulePath))
            {
            }

            public Func<string, Task<ScriptFileMarker[]>> Analyze { get; set; } = text => Task.FromResult(Markers(text));

            // Replaces the delay a run waits in before it analyzes.
            public Func<CancellationToken, Task> Delay { get; set; }

            public Action<DiagnosticsPublication> OnPublished { get; set; }

            public List<string> Analyzed
            {
                get
                {
                    lock (_gate)
                    {
                        return _analyzed.ToList();
                    }
                }
            }

            public List<DiagnosticsPublication> Snapshot()
            {
                lock (_gate)
                {
                    return _published.ToList();
                }
            }

            public Task WhenPublished(Func<List<DiagnosticsPublication>, bool> condition)
            {
                lock (_gate)
                {
                    if (condition(_published.ToList()))
                    {
                        return Task.CompletedTask;
                    }

                    TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(new(condition, done));
                    return done.Task;
                }
            }

            internal override Task DelayAsync(CancellationToken cancellationToken) => Delay is null ? base.DelayAsync(cancellationToken) : Delay(cancellationToken);

            internal override Task<ScriptFileMarker[]> AnalyzeScriptAsync(string contents)
            {
                lock (_gate)
                {
                    _analyzed.Add(contents);
                }

                return Analyze(contents);
            }

            internal override void PublishDiagnostics(PublishDiagnosticsParams diagnostics)
            {
                lock (_gate)
                {
                    DiagnosticsPublication publication = new(diagnostics.Uri, diagnostics.Diagnostics.Select(d => d.Message).ToArray());
                    _published.Add(publication);
                    OnPublished?.Invoke(publication);
                    List<DiagnosticsPublication> snapshot = _published.ToList();
                    foreach (var waiter in _waiters.Where(w => w.Key(snapshot)).ToList())
                    {
                        _waiters.Remove(waiter);
                        waiter.Value.TrySetResult(true);
                    }
                }
            }
        }

        // Delays that end only when the test releases them or the run is cancelled.
        private sealed class HeldDelays
        {
            private readonly System.Collections.Concurrent.BlockingCollection<TaskCompletionSource<bool>> _held = new();

            public Task Hold(CancellationToken cancellationToken)
            {
                TaskCompletionSource<bool> held = new(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.Register(() => held.TrySetCanceled(cancellationToken));
                _held.Add(held);
                return held.Task;
            }

            // The delay of the next run that reaches its delay.
            public TaskCompletionSource<bool> Next()
            {
                Assert.True(_held.TryTake(out TaskCompletionSource<bool> held, 30000), "No run reached its delay.");
                return held;
            }
        }

        private static ControlledAnalysisService CreateControlled(ConfigurationService configuration = null, WorkspaceService workspace = null) =>
            new(configuration ?? new ConfigurationService(), workspace ?? new WorkspaceService(NullLoggerFactory.Instance));

        private static ScriptFileMarker[] Markers(string text, bool withCorrection = false) => new[]
        {
            new ScriptFileMarker
            {
                Corrections = withCorrection ? new[] { new MarkerCorrection { Name = "fix", Edit = new ScriptRegion("", text, 1, 1, 0, 1, 1, 0) } } : null,
                Message = text,
                RuleName = "Test",
                Level = ScriptFileMarkerLevel.Warning,
                Source = "PSScriptAnalyzer",
                ScriptRegion = new ScriptRegion("", text, 1, 1, 0, 1, 1, 0),
            }
        };

        private static void SetDelay(AnalysisService service, int milliseconds) =>
            typeof(AnalysisService).GetField("_analysisDelayMillis", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(service, milliseconds);

        // What a code action request waits for before it reads the file's corrections.
        private static Task PublishTask(AnalysisService service, ScriptFile file)
        {
            var corrections = (System.Collections.IDictionary)typeof(AnalysisService).GetField(
                "_mostRecentCorrectionsByFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service);
            object entry = corrections[file];
            return (Task)entry.GetType().GetProperty("DiagnosticPublish").GetValue(entry);
        }

        private static CancellationToken OwningRun(AnalysisService service, ScriptFile file)
        {
            var corrections = (System.Collections.IDictionary)typeof(AnalysisService).GetField(
                "_mostRecentCorrectionsByFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(service);
            object entry = corrections[file];
            return (CancellationToken)entry.GetType().GetProperty("Run").GetValue(entry);
        }

        private static async Task Completed(Task task)
        {
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30))) != task)
            {
                throw new TimeoutException("The expected step never happened.");
            }

            await task;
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
