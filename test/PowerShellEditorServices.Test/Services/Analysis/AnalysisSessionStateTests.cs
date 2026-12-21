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

        private static AnalysisService CreateAnalysisService(InitialSessionState startupSessionState) => new(
            NullLoggerFactory.Instance,
            languageServer: null,
            configurationService: null,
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
    }
}
