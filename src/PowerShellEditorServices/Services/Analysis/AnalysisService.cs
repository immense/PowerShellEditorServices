// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.PowerShell.EditorServices.Hosting;
using Microsoft.PowerShell.EditorServices.Services.Analysis;
using Microsoft.PowerShell.EditorServices.Services.Configuration;
using Microsoft.PowerShell.EditorServices.Services.TextDocument;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol.Server;

namespace Microsoft.PowerShell.EditorServices.Services
{
    /// <summary>
    /// Provides a high-level service for performing semantic analysis
    /// of PowerShell scripts.
    /// </summary>
    internal class AnalysisService : IDisposable
    {
        /// <summary>
        /// Reliably generate an ID for a diagnostic record to track it.
        /// </summary>
        /// <param name="diagnostic">The diagnostic to generate an ID for.</param>
        /// <returns>A string unique to this diagnostic given where and what kind it is.</returns>
        internal static string GetUniqueIdFromDiagnostic(Diagnostic diagnostic)
        {
            Position start = diagnostic.Range.Start;
            Position end = diagnostic.Range.End;

            StringBuilder sb = new StringBuilder(256)
                .Append(diagnostic.Source ?? "?")
                .Append('_')
                .Append(diagnostic.Code?.IsString ?? true ? diagnostic.Code?.String : diagnostic.Code?.Long.ToString())
                .Append('_')
                .Append(diagnostic.Severity?.ToString() ?? "?")
                .Append('_')
                .Append(start.Line)
                .Append(':')
                .Append(start.Character)
                .Append('-')
                .Append(end.Line)
                .Append(':')
                .Append(end.Character);

            return sb.ToString();
        }

        /// <summary>
        /// Defines the list of Script Analyzer rules to include by default if
        /// no settings file is specified.
        /// </summary>
        internal static readonly string[] s_defaultRules = {
            "PSAvoidAssignmentToAutomaticVariable",
            "PSUseToExportFieldsInManifest",
            "PSMisleadingBacktick",
            "PSAvoidUsingCmdletAliases",
            "PSUseApprovedVerbs",
            "PSAvoidUsingPlainTextForPassword",
            "PSReservedCmdletChar",
            "PSReservedParams",
            "PSShouldProcess",
            "PSMissingModuleManifestField",
            "PSAvoidDefaultValueSwitchParameter",
            "PSUseDeclaredVarsMoreThanAssignments",
            "PSPossibleIncorrectComparisonWithNull",
            "PSAvoidDefaultValueForMandatoryParameter",
            "PSPossibleIncorrectUsageOfRedirectionOperator"
        };

        private readonly ILoggerFactory _loggerFactory;

        private readonly ILogger _logger;

        private readonly ILanguageServerFacade _languageServer;

        private readonly ConfigurationService _configurationService;

        private readonly WorkspaceService _workspaceService;

        private readonly int _analysisDelayMillis = 750;

        private readonly ConcurrentDictionary<ScriptFile, CorrectionTableEntry> _mostRecentCorrectionsByFile = new();

        private Lazy<PssaCmdletAnalysisEngine> _analysisEngineLazy;

        private CancellationTokenSource _diagnosticsCancellationTokenSource;

        // Files of the newest diagnostics run while it is still in its delay. A newer request cancels
        // that run, so it carries these files over. Guarded by _pendingDiagnosticsLock together with
        // swapping and cancelling _diagnosticsCancellationTokenSource, with which run owns each file
        // (CorrectionTableEntry.Run) and with committing and publishing results.
        private readonly object _pendingDiagnosticsLock = new();

        private ScriptFile[] _pendingDiagnosticsFiles = Array.Empty<ScriptFile>();

        private readonly string _pssaModulePath;

        private readonly InitialSessionState _startupSessionState;

        // The engines Build created. Every engine recreated from one shares its pools, so disposing these
        // closes all of this service's pools, whatever the engine Lazy holds (or has not created) by then.
        private readonly List<PssaCmdletAnalysisEngine> _builtEngines = new();

        private readonly object _builtEnginesLock = new();

        // Set under _builtEnginesLock and read without the lock by in-flight diagnostics.
        private volatile bool _disposeStarted;

        private string _pssaSettingsFilePath;

        public AnalysisService(
            ILoggerFactory loggerFactory,
            ILanguageServerFacade languageServer,
            ConfigurationService configurationService,
            WorkspaceService workspaceService,
            HostStartupInfo hostInfo)
        {
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<AnalysisService>();
            _languageServer = languageServer;
            _configurationService = configurationService;
            _workspaceService = workspaceService;
            _analysisEngineLazy = new Lazy<PssaCmdletAnalysisEngine>(InstantiateAnalysisEngine);
            _pssaModulePath = Path.Combine(hostInfo.BundledModulePath, "PSScriptAnalyzer");
            _startupSessionState = hostInfo.InitialSessionState;
        }

        /// <summary>
        /// Replaces how the engine creates its command lookup pool, for the engines this service creates.
        /// </summary>
        internal Func<RunspacePool, InitialSessionState, RunspacePool> CommandLookupPoolFactory { get; set; }

        /// <summary>
        /// The analysis engine to use for running script analysis.
        /// </summary>
        internal PssaCmdletAnalysisEngine AnalysisEngine => _analysisEngineLazy?.Value;

        /// <summary>
        /// Sets up a script analysis run, eventually returning the result.
        /// </summary>
        /// <param name="filesToAnalyze">The files to run script analysis on.</param>
        /// <returns>A task that finishes when script diagnostics have been published.</returns>
        public void StartScriptDiagnostics(ScriptFile[] filesToAnalyze)
        {
            if (!_configurationService.CurrentSettings.ScriptAnalysis.Enable)
            {
                return;
            }

            EnsureEngineSettingsCurrent();
            ScheduleDiagnostics(filesToAnalyze);
        }

        private void ScheduleDiagnostics(ScriptFile[] filesToAnalyze, bool onlyOpenFiles = false)
        {
            lock (_pendingDiagnosticsLock)
            {
                // Closing a file takes this lock after marking it closed, so a file seen open here is
                // either analyzed on behalf of this run or cleared (and disowned) right after.
                if (onlyOpenFiles)
                {
                    filesToAnalyze = filesToAnalyze.Where(file => file.IsOpen).ToArray();
                    if (filesToAnalyze.Length == 0)
                    {
                        return;
                    }
                }

                // A run still in its delay has not analyzed its files and is about to be cancelled,
                // so this run takes them over. A run past its delay clears them and finishes on its own.
                filesToAnalyze = _pendingDiagnosticsFiles
                    .Where(pending => !filesToAnalyze.Any(file => file.DocumentUri.Equals(pending.DocumentUri)))
                    .Concat(filesToAnalyze)
                    .ToArray();
                _pendingDiagnosticsFiles = filesToAnalyze;

                CancellationTokenSource cancellationSource = new();
                if (filesToAnalyze.Length > 0)
                {
                    // Read under the lock: a newer request disposes this source as soon as it takes the lock.
                    // The run itself is not cancellable, it returns once its token is cancelled.
                    CancellationToken runToken = cancellationSource.Token;
                    Task analysisTask = Task.Run(() => DelayThenInvokeDiagnosticsAsync(filesToAnalyze, runToken));

                    // This run now owns these files: an older run that is still analyzing them must not
                    // publish over it. Any next corrections request will wait for this diagnostics publication.
                    foreach (ScriptFile file in filesToAnalyze)
                    {
                        CorrectionTableEntry fileCorrectionsEntry = _mostRecentCorrectionsByFile.GetOrAdd(
                            file,
                            CorrectionTableEntry.CreateForFile);

                        fileCorrectionsEntry.Run = runToken;
                        fileCorrectionsEntry.DiagnosticPublish = analysisTask;
                    }
                }

                // Cancel last: ending the old run resumes the corrections requests that wait for it,
                // and they must find the new run to wait for.
                CancellationTokenSource oldTaskCancellation = Interlocked.Exchange(ref _diagnosticsCancellationTokenSource, cancellationSource);
                if (oldTaskCancellation is not null)
                {
                    try
                    {
                        oldTaskCancellation.Cancel();
                        oldTaskCancellation.Dispose();
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "Exception occurred while cancelling analysis task");
                    }
                }
            }
        }

        /// <summary>
        /// Formats a PowerShell script with the given settings.
        /// </summary>
        /// <param name="scriptFileContents">The script to format.</param>
        /// <param name="formatSettings">The settings to use with the formatter.</param>
        /// <param name="formatRange">Optionally, the range that should be formatted.</param>
        /// <returns>The text of the formatted PowerShell script.</returns>
        public Task<string> FormatAsync(string scriptFileContents, Hashtable formatSettings, int[] formatRange = null)
        {
            EnsureEngineSettingsCurrent();
            return AnalysisEngine.FormatAsync(scriptFileContents, formatSettings, formatRange);
        }

        /// <summary>
        /// Get comment help text for a PowerShell function definition.
        /// </summary>
        /// <param name="functionText">The text of the function to get comment help for.</param>
        /// <param name="helpLocation">A string referring to which location comment help should be placed around the function.</param>
        /// <param name="forBlockComment">If true, block comment help will be supplied.</param>
        /// <returns></returns>
        public async Task<string> GetCommentHelpText(string functionText, string helpLocation, bool forBlockComment)
        {
            if (AnalysisEngine is null)
            {
                return null;
            }

            Hashtable commentHelpSettings = GetCommentHelpRuleSettings(helpLocation, forBlockComment);

            ScriptFileMarker[] analysisResults = await AnalysisEngine.AnalyzeScriptAsync(functionText, commentHelpSettings).ConfigureAwait(false);

            if (analysisResults.Length == 0 || !analysisResults[0].Corrections.Any())
            {
                return null;
            }

            return analysisResults[0].Corrections.First().Edit.Text;
        }

        /// <summary>
        /// Get the most recent corrections computed for a given script file.
        /// </summary>
        /// <param name="uri">The URI string of the file to get code actions for.</param>
        /// <returns>A thread-safe readonly dictionary of the code actions of the particular file.</returns>
        public async Task<IReadOnlyDictionary<string, IEnumerable<MarkerCorrection>>> GetMostRecentCodeActionsForFileAsync(DocumentUri uri)
        {
            if (!_workspaceService.TryGetFile(uri, out ScriptFile file)
                || !_mostRecentCorrectionsByFile.TryGetValue(file, out CorrectionTableEntry corrections))
            {
                return null;
            }

            // Wait for diagnostics to be published for this file. A newer request may have taken the file
            // over meanwhile, and the run that was awaited then drops its result: wait for the newer one too.
            Task published;
            do
            {
                published = corrections.DiagnosticPublish;
                await published.ConfigureAwait(false);
            }
            while (published != corrections.DiagnosticPublish);

            return corrections.Corrections;
        }

        /// <summary>
        /// Clear all diagnostic markers for a given file.
        /// </summary>
        /// <param name="file">The file to clear markers in.</param>
        /// <returns>A task that ends when all markers in the file have been cleared.</returns>
        public void ClearMarkers(ScriptFile file)
        {
            lock (_pendingDiagnosticsLock)
            {
                // No run owns the file any more, so none publishes for it or takes it over.
                _pendingDiagnosticsFiles = _pendingDiagnosticsFiles
                    .Where(pending => !pending.DocumentUri.Equals(file.DocumentUri))
                    .ToArray();
                _mostRecentCorrectionsByFile.GetOrAdd(file, CorrectionTableEntry.CreateForFile).Run = default;
                PublishScriptDiagnostics(file, new List<ScriptFileMarker>());
            }
        }

        /// <summary>
        /// Event subscription method to be run when PSES configuration has been updated.
        /// </summary>
        /// <param name="_">The sender of the configuration update event.</param>
        /// <param name="settings">The new language server settings.</param>
        public void OnConfigurationUpdated(object _, LanguageServerSettings settings)
        {
            if (settings.ScriptAnalysis.Enable)
            {
                InitializeAnalysisEngineToCurrentSettings();
            }
        }

        private void EnsureEngineSettingsCurrent()
        {
            if (_analysisEngineLazy is null
                    || (_pssaSettingsFilePath is not null
                        && !File.Exists(_pssaSettingsFilePath)))
            {
                InitializeAnalysisEngineToCurrentSettings();
            }
        }

        private void InitializeAnalysisEngineToCurrentSettings()
        {
            // We may be triggered after the lazy factory is set,
            // but before it's been able to instantiate
            if (_analysisEngineLazy is null)
            {
                _analysisEngineLazy = new Lazy<PssaCmdletAnalysisEngine>(InstantiateAnalysisEngine);
                return;
            }
            else if (!_analysisEngineLazy.IsValueCreated)
            {
                return;
            }

            // Retrieve the current script analysis engine so we can recreate it after we've overridden it
            PssaCmdletAnalysisEngine currentAnalysisEngine = AnalysisEngine;

            // Set the new engine factory
            _analysisEngineLazy = new Lazy<PssaCmdletAnalysisEngine>(() => RecreateAnalysisEngine(currentAnalysisEngine));

            // The settings file may have changed on disk or in the configuration. The open files keep their
            // problems until the new analysis replaces them: clearing them would leave nothing to show.
            ScheduleDiagnostics(_workspaceService.GetOpenedFiles().ToArray(), onlyOpenFiles: true);
        }

        internal PssaCmdletAnalysisEngine InstantiateAnalysisEngine()
        {
            PssaCmdletAnalysisEngine.Builder pssaCmdletEngineBuilder = new(_loggerFactory);

            // If there's a settings file use that
            if (TryFindSettingsFile(out string settingsFilePath))
            {
                _logger.LogInformation($"Configuring PSScriptAnalyzer with rules at '{settingsFilePath}'");
                _pssaSettingsFilePath = settingsFilePath;
                pssaCmdletEngineBuilder.WithSettingsFile(settingsFilePath);
            }
            else
            {
                _logger.LogInformation("PSScriptAnalyzer settings file not found. Falling back to default rules");
                pssaCmdletEngineBuilder.WithIncludedRules(s_defaultRules);
            }

            if (CommandLookupPoolFactory is not null)
            {
                pssaCmdletEngineBuilder.WithCommandLookupPoolFactory(CommandLookupPoolFactory);
            }

            return TrackBuiltEngine(pssaCmdletEngineBuilder.Build(_pssaModulePath, _startupSessionState));
        }

        // A pending analysis can still build the engine after the session has closed: such an engine is
        // disposed as soon as Build returns.
        private PssaCmdletAnalysisEngine TrackBuiltEngine(PssaCmdletAnalysisEngine engine)
        {
            lock (_builtEnginesLock)
            {
                if (!_disposeStarted)
                {
                    _builtEngines.Add(engine);
                    return engine;
                }
            }

            engine.Dispose();
            return engine;
        }

        private PssaCmdletAnalysisEngine RecreateAnalysisEngine(PssaCmdletAnalysisEngine oldAnalysisEngine)
        {
            if (TryFindSettingsFile(out string settingsFilePath))
            {
                _logger.LogInformation($"Recreating analysis engine with rules at '{settingsFilePath}'");
                _pssaSettingsFilePath = settingsFilePath;
                return oldAnalysisEngine.RecreateWithNewSettings(settingsFilePath);
            }

            // Without this a deleted settings file would rebuild the engine on every request.
            _pssaSettingsFilePath = null;

            _logger.LogInformation("PSScriptAnalyzer settings file not found. Falling back to default rules");
            return oldAnalysisEngine.RecreateWithRules(s_defaultRules);
        }

        private bool TryFindSettingsFile(out string settingsFilePath)
        {
            string configuredPath = _configurationService?.CurrentSettings.ScriptAnalysis.SettingsPath;

            if (string.IsNullOrEmpty(configuredPath))
            {
                settingsFilePath = null;
                return false;
            }

            settingsFilePath = _workspaceService?.ResolveWorkspacePath(configuredPath);

            if (settingsFilePath is null
                || !File.Exists(settingsFilePath))
            {
                _logger.LogInformation($"Unable to find PSSA settings file at '{configuredPath}'. Loading default rules.");
                settingsFilePath = null;
                return false;
            }

            return true;
        }

        internal async Task DelayThenInvokeDiagnosticsAsync(ScriptFile[] filesToAnalyze, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await DelayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            // Cancelling happens under this lock, so either a newer request has already taken over
            // these files, or none will: nothing is left to carry over once analysis starts.
            lock (_pendingDiagnosticsLock)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _pendingDiagnosticsFiles = Array.Empty<ScriptFile>();
            }

            // If we've made it past the delay period then we don't care
            // about the cancellation token anymore.  This could happen
            // when the user stops typing for long enough that the delay
            // period ends but then starts typing while analysis is going
            // on.  It makes sense to send back the results from the first
            // delay period while the second one is ticking away.

            foreach (ScriptFile scriptFile in filesToAnalyze)
            {
                if (_disposeStarted)
                {
                    return;
                }

                // A file that was closed, or requested again by a newer run, is no longer this run's to analyze.
                string contents;
                lock (_pendingDiagnosticsLock)
                {
                    if (!IsOwnedBy(scriptFile, cancellationToken))
                    {
                        continue;
                    }

                    contents = scriptFile.Contents;
                }

                ScriptFileMarker[] semanticMarkers;
                try
                {
                    semanticMarkers = await AnalyzeScriptAsync(contents).ConfigureAwait(false);
                }
                catch (Exception e) when (_disposeStarted)
                {
                    // Shutdown can close the runspace pool while PowerShell is invoking the analyzer.
                    _logger.LogDebug(e, "Analysis stopped during disposal");
                    return;
                }

                if (_disposeStarted)
                {
                    return;
                }

                // Committing and publishing happen under the lock that hands out ownership, so a result
                // that was overtaken while it was computed is dropped instead of published last.
                lock (_pendingDiagnosticsLock)
                {
                    if (!IsOwnedBy(scriptFile, cancellationToken))
                    {
                        continue;
                    }

                    // Clear existing PSScriptAnalyzer markers (but keep parser errors where the source is "PowerShell")
                    // so that they are not duplicated when re-opening files.
                    scriptFile.DiagnosticMarkers.RemoveAll(m => m.Source == "PSScriptAnalyzer");
                    scriptFile.DiagnosticMarkers.AddRange(semanticMarkers);

                    PublishScriptDiagnostics(scriptFile);
                }
            }
        }

        // Call under _pendingDiagnosticsLock. A file no request ever named is nobody's, so any run may have it.
        private bool IsOwnedBy(ScriptFile scriptFile, CancellationToken run) =>
            !_mostRecentCorrectionsByFile.TryGetValue(scriptFile, out CorrectionTableEntry entry) || entry.Run == run;

        private void PublishScriptDiagnostics(ScriptFile scriptFile) => PublishScriptDiagnostics(scriptFile, scriptFile.DiagnosticMarkers);

        private void PublishScriptDiagnostics(ScriptFile scriptFile, List<ScriptFileMarker> markers)
        {
            // NOTE: Sometimes we have null markers for reasons we don't yet know, but we need to
            // remove them.
            _ = markers.RemoveAll(m => m is null);
            Diagnostic[] diagnostics = new Diagnostic[markers.Count];

            CorrectionTableEntry fileCorrections = _mostRecentCorrectionsByFile.GetOrAdd(
                scriptFile,
                CorrectionTableEntry.CreateForFile);

            fileCorrections.Corrections.Clear();

            for (int i = 0; i < markers.Count; i++)
            {
                ScriptFileMarker marker = markers[i];

                Diagnostic diagnostic = GetDiagnosticFromMarker(marker);

                if (marker.Corrections is not null)
                {
                    string diagnosticId = GetUniqueIdFromDiagnostic(diagnostic);
                    fileCorrections.Corrections[diagnosticId] = marker.Corrections;
                }

                diagnostics[i] = diagnostic;
            }

            PublishDiagnostics(new PublishDiagnosticsParams
            {
                Uri = scriptFile.DocumentUri,
                Diagnostics = new Container<Diagnostic>(diagnostics)
            });
        }

        // Tests replace these three to control when a run leaves its delay and ends, and to see what the client receives.
        internal virtual Task DelayAsync(CancellationToken cancellationToken) => Task.Delay(_analysisDelayMillis, cancellationToken);

        internal virtual Task<ScriptFileMarker[]> AnalyzeScriptAsync(string contents) => AnalysisEngine.AnalyzeScriptAsync(contents);

        internal virtual void PublishDiagnostics(PublishDiagnosticsParams diagnostics) => _languageServer?.TextDocument.PublishDiagnostics(diagnostics);

        private static Diagnostic GetDiagnosticFromMarker(ScriptFileMarker scriptFileMarker)
        {
            return new Diagnostic
            {
                Severity = MapDiagnosticSeverity(scriptFileMarker.Level),
                Message = scriptFileMarker.Message,
                Code = scriptFileMarker.RuleName,
                Source = scriptFileMarker.Source,
                Range = new Range
                {
                    Start = new Position
                    {
                        Line = scriptFileMarker.ScriptRegion.StartLineNumber - 1,
                        Character = scriptFileMarker.ScriptRegion.StartColumnNumber - 1
                    },
                    End = new Position
                    {
                        Line = scriptFileMarker.ScriptRegion.EndLineNumber - 1,
                        Character = scriptFileMarker.ScriptRegion.EndColumnNumber - 1
                    }
                }
            };
        }

        private static DiagnosticSeverity MapDiagnosticSeverity(ScriptFileMarkerLevel markerLevel)
        {
            return markerLevel switch
            {
                ScriptFileMarkerLevel.Error => DiagnosticSeverity.Error,
                ScriptFileMarkerLevel.Warning => DiagnosticSeverity.Warning,
                ScriptFileMarkerLevel.Information => DiagnosticSeverity.Information,
                _ => DiagnosticSeverity.Error,
            };
        }

        private static Hashtable GetCommentHelpRuleSettings(string helpLocation, bool forBlockComment)
        {
            return new Hashtable {
                { "Rules", new Hashtable {
                    { "PSProvideCommentHelp", new Hashtable {
                        { "Enable", true },
                        { "ExportedOnly", false },
                        { "BlockComment", forBlockComment },
                        { "VSCodeSnippetCorrection", true },
                        { "Placement", helpLocation }}
                    }}},
                { "IncludeRules", "PSProvideCommentHelp" }};
        }

        #region IDisposable Support
        private bool disposedValue; // To detect redundant calls

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    PssaCmdletAnalysisEngine[] builtEngines;
                    lock (_builtEnginesLock)
                    {
                        _disposeStarted = true;
                        builtEngines = _builtEngines.ToArray();
                    }

                    // Cancel first: disposing the source does not cancel a pending delayed analysis.
                    // Requests swap and dispose the source under this lock too.
                    lock (_pendingDiagnosticsLock)
                    {
                        _diagnosticsCancellationTokenSource?.Cancel();
                        _diagnosticsCancellationTokenSource?.Dispose();
                        _diagnosticsCancellationTokenSource = null;
                    }

                    foreach (PssaCmdletAnalysisEngine builtEngine in builtEngines)
                    {
                        builtEngine.Dispose();
                    }
                }

                disposedValue = true;
            }
        }

        // This code added to correctly implement the disposable pattern.
        public void Dispose() =>
            // Do not change this code. Put cleanup code in Dispose(bool disposing) above.
            Dispose(true);
        #endregion

        /// <summary>
        /// Tracks corrections suggested by PSSA for a given file,
        /// so that after a diagnostics request has fired,
        /// a code action request can look up that file,
        /// wait for analysis to finish if needed,
        /// and then fetch the corrections set in the table entry by PSSA.
        /// </summary>
        private class CorrectionTableEntry
        {
            public static CorrectionTableEntry CreateForFile(ScriptFile _) => new();

            public CorrectionTableEntry()
            {
                Corrections = new ConcurrentDictionary<string, IEnumerable<MarkerCorrection>>();
                DiagnosticPublish = Task.CompletedTask;
            }

            public ConcurrentDictionary<string, IEnumerable<MarkerCorrection>> Corrections { get; }

            public Task DiagnosticPublish { get; set; }

            // The newest run asked to analyze the file; default once the file is closed.
            public CancellationToken Run { get; set; }
        }
    }
}
