// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.PowerShell.EditorServices.Services.TextDocument;
using Microsoft.PowerShell.EditorServices.Utility;

namespace Microsoft.PowerShell.EditorServices.Services.Analysis
{
    using System.Management.Automation;
    using System.Management.Automation.Runspaces;

    /// <summary>
    /// PowerShell script analysis engine that uses PSScriptAnalyzer
    /// cmdlets run through a PowerShell API to drive analysis.
    /// </summary>
    internal class PssaCmdletAnalysisEngine : IDisposable
    {
        private const string CommandLookupPoolParameter = "CommandLookupPool";

        /// <summary>
        /// Builder for the PssaCmdletAnalysisEngine allowing settings configuration.
        /// </summary>
        public class Builder
        {
            private readonly ILoggerFactory _loggerFactory;

            private object _settingsParameter;

            private string[] _rules;

            private Func<RunspacePool, InitialSessionState, RunspacePool> _createCommandLookupPool;

            /// <summary>
            /// Create a builder for PssaCmdletAnalysisEngine construction.
            /// </summary>
            /// <param name="loggerFactory">The logger to use.</param>
            public Builder(ILoggerFactory loggerFactory) => _loggerFactory = loggerFactory;

            /// <summary>
            /// Uses a settings file for PSSA rule configuration.
            /// </summary>
            /// <param name="settingsPath">The absolute path to the settings file.</param>
            /// <returns>The builder for chaining.</returns>
            public Builder WithSettingsFile(string settingsPath)
            {
                _settingsParameter = settingsPath;
                return this;
            }

            /// <summary>
            /// Uses a set of unconfigured rules for PSSA configuration.
            /// </summary>
            /// <param name="rules">The rules for PSSA to run.</param>
            /// <returns>The builder for chaining.</returns>
            public Builder WithIncludedRules(string[] rules)
            {
                _rules = rules;
                return this;
            }

            /// <summary>
            /// Replaces how the command lookup pool is created. The factory gets the analysis pool and the
            /// startup session state, and returns an open pool or null.
            /// </summary>
            internal Builder WithCommandLookupPoolFactory(Func<RunspacePool, InitialSessionState, RunspacePool> createCommandLookupPool)
            {
                _createCommandLookupPool = createCommandLookupPool;
                return this;
            }

            /// <summary>
            /// Attempts to build a PssaCmdletAnalysisEngine with the given configuration.
            /// If PSScriptAnalyzer cannot be found, this will return null.
            /// </summary>
            /// <param name="pssaModulePath">The PSScriptAnalyzer module to import.</param>
            /// <param name="startupSessionState">
            /// The host's session state, or null for a default state. Analysis runs in a copy of it, and
            /// PSScriptAnalyzer looks commands up in a pool built from it, so rules see the host's commands.
            /// </param>
            /// <returns>A newly configured PssaCmdletAnalysisEngine, or null if PSScriptAnalyzer cannot be found.</returns>
            public PssaCmdletAnalysisEngine Build(string pssaModulePath, InitialSessionState startupSessionState = null)
            {
                // RunspacePool takes care of queuing commands for us so we do not
                // need to worry about executing concurrent commands
                ILogger logger = _loggerFactory.CreateLogger<PssaCmdletAnalysisEngine>();

                logger.LogDebug("Creating PSScriptAnalyzer runspace with module at: '{Path}'", pssaModulePath);
                RunspacePool pssaRunspacePool = CreatePssaRunspacePool(pssaModulePath, startupSessionState);
                RunspacePool commandLookupPool = TryCreateCommandLookupPool(logger, pssaRunspacePool, startupSessionState);
                PssaCmdletAnalysisEngine cmdletAnalysisEngine = new(logger, pssaRunspacePool, commandLookupPool, _rules, _settingsParameter);
                cmdletAnalysisEngine.LogAvailablePssaFeatures();
                return cmdletAnalysisEngine;
            }

            // Analysis must not depend on the lookup pool: without one, PSScriptAnalyzer uses its stock lookups.
            private RunspacePool TryCreateCommandLookupPool(ILogger logger, RunspacePool analysisPool, InitialSessionState startupSessionState)
            {
                if (startupSessionState is null)
                {
                    return null;
                }

                try
                {
                    RunspacePool commandLookupPool = _createCommandLookupPool is null
                        ? CreateCommandLookupPool(analysisPool, startupSessionState, logger)
                        : _createCommandLookupPool(analysisPool, startupSessionState);
                    if (commandLookupPool is null)
                    {
                        logger.LogInformation("PSScriptAnalyzer command lookup pool unavailable; rules will look commands up in a default session state");
                    }

                    return commandLookupPool;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Could not create the PSScriptAnalyzer command lookup pool; rules will look commands up in a default session state");
                    return null;
                }
            }
        }

        /// <summary>
        /// The indentation to add when the logger lists errors.
        /// </summary>
        private static readonly string s_indentJoin = Environment.NewLine + "    ";

        private static readonly IReadOnlyCollection<PSObject> s_emptyDiagnosticResult = new Collection<PSObject>();

        private static readonly ScriptFileMarkerLevel[] s_scriptMarkerLevels = new[]
        {
            ScriptFileMarkerLevel.Error,
            ScriptFileMarkerLevel.Warning,
            ScriptFileMarkerLevel.Information
        };

        private readonly ILogger _logger;

        private readonly RunspacePool _analysisRunspacePool;

        // Built from the host's startup state and passed to PSScriptAnalyzer, which looks commands up in it.
        // Shared with the engines that RecreateWith* returns, and disposed with the analysis pool.
        internal readonly RunspacePool _commandLookupPool;

        internal readonly object _settingsParameter;

        internal readonly string[] _rulesToInclude;

        private PssaCmdletAnalysisEngine(
            ILogger logger,
            RunspacePool analysisRunspacePool,
            RunspacePool commandLookupPool,
            string[] rulesToInclude = default,
            object analysisSettingsParameter = default)
        {
            _logger = logger;
            _analysisRunspacePool = analysisRunspacePool;
            _commandLookupPool = commandLookupPool;
            _rulesToInclude = rulesToInclude;
            _settingsParameter = analysisSettingsParameter;
        }

        /// <summary>
        /// Format a script given its contents.
        /// TODO: This needs to be cancellable.
        /// </summary>
        /// <param name="scriptDefinition">The full text of a script.</param>
        /// <param name="formatSettings">The formatter settings to use.</param>
        /// <param name="rangeList">A possible range over which to run the formatter.</param>
        /// <returns>Formatted script as string</returns>
        public async Task<string> FormatAsync(string scriptDefinition, Hashtable formatSettings, int[] rangeList)
        {
            // We cannot use Range type therefore this workaround of using -1 default value.
            // Invoke-Formatter throws a ParameterBinderValidationException if the ScriptDefinition is an empty string.
            if (string.IsNullOrEmpty(scriptDefinition))
            {
                _logger.LogDebug("Script Definition was: " + scriptDefinition is null ? "null" : "empty string");
                return scriptDefinition;
            }

            PSCommand psCommand = new PSCommand()
                .AddCommand("Invoke-Formatter")
                .AddParameter("ScriptDefinition", scriptDefinition)
                .AddParameter("Settings", formatSettings);

            if (rangeList is not null)
            {
                psCommand.AddParameter("Range", rangeList);
            }

            AddCommandLookupPool(psCommand);

            PowerShellResult result = await InvokePowerShellAsync(psCommand).ConfigureAwait(false);

            if (result is null)
            {
                _logger.LogError("Formatter returned null result");
                return null;
            }

            if (result.HasErrors)
            {
                StringBuilder errorBuilder = new StringBuilder().Append(s_indentJoin);
                foreach (ErrorRecord err in result.Errors)
                {
                    errorBuilder.Append(err).Append(s_indentJoin);
                }
                _logger.LogWarning($"Errors found while formatting file: {errorBuilder}");
                return null;
            }

            foreach (PSObject resultObj in result.Output)
            {
                if (resultObj?.BaseObject is string formatResult)
                {
                    return formatResult;
                }
            }

            _logger.LogError("Couldn't get result from output. Returning null.");
            return null;
        }

        /// <summary>
        /// Analyze a given script using PSScriptAnalyzer.
        /// </summary>
        /// <param name="scriptContent">The contents of the script to analyze.</param>
        /// <returns>An array of markers indicating script analysis diagnostics.</returns>
        public Task<ScriptFileMarker[]> AnalyzeScriptAsync(string scriptContent) => AnalyzeScriptAsync(scriptContent, settings: null);

        /// <summary>
        /// Analyze a given script using PSScriptAnalyzer.
        /// </summary>
        /// <param name="scriptContent">The contents of the script to analyze.</param>
        /// <param name="settings">The settings file to use in this instance of analysis.</param>
        /// <returns>An array of markers indicating script analysis diagnostics.</returns>
        public Task<ScriptFileMarker[]> AnalyzeScriptAsync(string scriptContent, Hashtable settings)
        {
            // When a new, empty file is created there are by definition no issues.
            // Furthermore, if you call Invoke-ScriptAnalyzer with an empty ScriptDefinition
            // it will generate a ParameterBindingValidationException.
            if (string.IsNullOrEmpty(scriptContent))
            {
                return Task.FromResult(Array.Empty<ScriptFileMarker>());
            }

            PSCommand command = new PSCommand()
                .AddCommand("Invoke-ScriptAnalyzer")
                .AddParameter("ScriptDefinition", scriptContent)
                .AddParameter("Severity", s_scriptMarkerLevels);

            object settingsValue = settings ?? _settingsParameter;
            if (settingsValue is not null)
            {
                command.AddParameter("Settings", settingsValue);
            }
            else
            {
                command.AddParameter("IncludeRule", _rulesToInclude);
            }

            AddCommandLookupPool(command);

            return GetSemanticMarkersFromCommandAsync(command);
        }

        public PssaCmdletAnalysisEngine RecreateWithNewSettings(string settingsPath) => new(
            _logger,
            _analysisRunspacePool,
            _commandLookupPool,
            rulesToInclude: null,
            analysisSettingsParameter: settingsPath);

        public PssaCmdletAnalysisEngine RecreateWithRules(string[] rules) => new(
            _logger,
            _analysisRunspacePool,
            _commandLookupPool,
            rulesToInclude: rules,
            analysisSettingsParameter: null);

        #region IDisposable Support
        private bool disposedValue; // To detect redundant calls

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    try
                    {
                        _analysisRunspacePool.Dispose();
                    }
                    finally
                    {
                        _commandLookupPool?.Dispose();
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

        // Only Invoke-ScriptAnalyzer and Invoke-Formatter take the pool: both reach PSScriptAnalyzer's command
        // cache. Get-ScriptAnalyzerRule makes no lookup and must not get the parameter.
        private void AddCommandLookupPool(PSCommand command)
        {
            if (_commandLookupPool is not null)
            {
                command.AddParameter(CommandLookupPoolParameter, _commandLookupPool);
            }
        }

        private async Task<ScriptFileMarker[]> GetSemanticMarkersFromCommandAsync(PSCommand command)
        {
            PowerShellResult result = await InvokePowerShellAsync(command).ConfigureAwait(false);

            IReadOnlyCollection<PSObject> diagnosticResults = result?.Output ?? s_emptyDiagnosticResult;
            _logger.LogDebug(string.Format("Found {0} violations", diagnosticResults.Count));

            ScriptFileMarker[] scriptMarkers = new ScriptFileMarker[diagnosticResults.Count];
            int i = 0;
            foreach (PSObject diagnostic in diagnosticResults)
            {
                scriptMarkers[i] = ScriptFileMarker.FromDiagnosticRecord(diagnostic);
                i++;
            }

            return scriptMarkers;
        }

        // TODO: Deduplicate this logic and cleanup using lessons learned from pipeline rewrite.
        private Task<PowerShellResult> InvokePowerShellAsync(PSCommand command) => Task.Run(() => InvokePowerShell(command));

        private PowerShellResult InvokePowerShell(PSCommand command)
        {
            using PowerShell pwsh = PowerShell.Create(RunspaceMode.NewRunspace);
            pwsh.RunspacePool = _analysisRunspacePool;
            pwsh.Commands = command;
            PowerShellResult result = null;
            try
            {
                Collection<PSObject> output = pwsh.Invoke();
                PSDataCollection<ErrorRecord> errors = pwsh.Streams.Error;
                result = new PowerShellResult(output, errors, pwsh.HadErrors);
            }
            catch (CommandNotFoundException ex)
            {
                // This exception is possible if the module path loaded
                // is wrong even though PSScriptAnalyzer is available as a module
                _logger.LogError(ex.Message);
            }
            catch (CmdletInvocationException ex)
            {
                // We do not want to crash EditorServices for exceptions caused by cmdlet invocation.
                // The main reasons that cause the exception are:
                // * PSCmdlet.WriteOutput being called from another thread than Begin/Process
                // * CompositionContainer.ComposeParts complaining that "...Only one batch can be composed at a time"
                // * PSScriptAnalyzer not being able to find its PSScriptAnalyzer.psd1 because we are hosted by an Assembly other than pwsh.exe
                string message = ex.Message;
                if (!string.IsNullOrEmpty(ex.ErrorRecord.FullyQualifiedErrorId))
                {
                    // Microsoft.PowerShell.EditorServices.Services.Analysis.PssaCmdletAnalysisEngine: Exception of type 'System.Exception' was thrown. |
                    message += $" | {ex.ErrorRecord.FullyQualifiedErrorId}";
                }
                _logger.LogError(message);
            }

            return result;
        }

        /// <summary>
        /// Log the features available from the PSScriptAnalyzer module that has been imported
        /// for use with the AnalysisService.
        /// </summary>
        private void LogAvailablePssaFeatures()
        {
            // Save ourselves some work here
            if (!_logger.IsEnabled(LogLevel.Debug))
            {
                return;
            }

            StringBuilder sb = new();
            sb.AppendLine("PSScriptAnalyzer successfully imported:").AppendLine("    Available Rules:");

            // Log available rules
            foreach (string ruleName in GetPSScriptAnalyzerRules())
            {
                sb.Append("        ").AppendLine(ruleName);
            }

            _logger.LogDebug(sb.ToString());
        }

        /// <summary>
        /// Returns a list of builtin-in PSScriptAnalyzer rules
        /// </summary>
        private IEnumerable<string> GetPSScriptAnalyzerRules()
        {
            PowerShellResult getRuleResult = InvokePowerShell(new PSCommand().AddCommand("Get-ScriptAnalyzerRule"));
            if (getRuleResult is null)
            {
                _logger.LogWarning("Get-ScriptAnalyzerRule returned null result");
                return Enumerable.Empty<string>();
            }

            List<string> ruleNames = new(getRuleResult.Output.Count);
            foreach (PSObject rule in getRuleResult.Output)
            {
                ruleNames.Add((string)rule.Members["RuleName"].Value);
            }

            return ruleNames;
        }

        /// <summary>
        /// Create the pool PSScriptAnalyzer looks commands up in: up to 10 runspaces from the startup state, each
        /// with a default host. Returns null when the loaded PSScriptAnalyzer does not take -CommandLookupPool.
        /// </summary>
        private static RunspacePool CreateCommandLookupPool(RunspacePool analysisPool, InitialSessionState startupSessionState, ILogger logger)
        {
            if (!PssaTakesCommandLookupPool(analysisPool, logger))
            {
                return null;
            }

            // The one-argument overload gives the pool a default host and its own copy of the state.
            RunspacePool commandLookupPool = RunspaceFactory.CreateRunspacePool(startupSessionState);
            commandLookupPool.SetMaxRunspaces(10);
            try
            {
                commandLookupPool.Open();
            }
            catch
            {
                commandLookupPool.Dispose();
                throw;
            }

            return commandLookupPool;
        }

        private static bool PssaTakesCommandLookupPool(RunspacePool analysisPool, ILogger logger)
        {
            using PowerShell pwsh = PowerShell.Create(RunspaceMode.NewRunspace);
            pwsh.RunspacePool = analysisPool;
            pwsh.AddCommand("Get-Command").AddParameter("Name", new[] { "Invoke-ScriptAnalyzer", "Invoke-Formatter" });
            Collection<CommandInfo> commands = pwsh.Invoke<CommandInfo>();
            bool supported = commands.Count == 2 && commands.All(command => command.Parameters.ContainsKey(CommandLookupPoolParameter));
            if (commands.Count < 2 || pwsh.HadErrors)
            {
                logger.LogWarning(
                    "Get-Command for Invoke-ScriptAnalyzer and Invoke-Formatter found [{Commands}]. Errors: {Errors}",
                    string.Join(", ", commands.Select(command => command.Name)),
                    string.Join(Environment.NewLine, pwsh.Streams.Error));
            }
            else if (!supported)
            {
                logger.LogInformation("PSScriptAnalyzer does not take -CommandLookupPool");
            }

            return supported;
        }

        /// <summary>
        /// Create a new runspace pool around a PSScriptAnalyzer module for asynchronous script analysis tasks.
        /// This looks for the latest version of PSScriptAnalyzer on the path and loads that.
        /// </summary>
        /// <returns>A runspace pool with PSScriptAnalyzer loaded for running script analysis tasks.</returns>
        private static RunspacePool CreatePssaRunspacePool(string pssaModulePath, InitialSessionState startupSessionState)
        {
            using PowerShell pwsh = PowerShell.Create(RunspaceMode.NewRunspace);

            // Now that we know where the PSScriptAnalyzer we want to use is, create a base
            // session state with PSScriptAnalyzer loaded. Without a startup state we use
            // `CreateDefault2()`, which loads `Microsoft.PowerShell.Core` only. With one, rules
            // see the host's commands and aliases. Copy it first: the host builds its own
            // runspaces from the same object, and the changes below must not reach them.
            InitialSessionState sessionState = startupSessionState?.Clone() ?? InitialSessionState.CreateDefault2();

            // We set the runspace's execution policy `Bypass` so we can always import our bundled
            // PSScriptAnalyzer module.
            if (VersionUtils.IsWindows)
            {
                sessionState.ExecutionPolicy = ExecutionPolicy.Bypass;
            }

            sessionState.ImportPSModulesFromPath(pssaModulePath);

            RunspacePool runspacePool = RunspaceFactory.CreateRunspacePool(sessionState);

            runspacePool.SetMaxRunspaces(1);
            runspacePool.ThreadOptions = PSThreadOptions.ReuseThread;
            runspacePool.Open();

            return runspacePool;
        }

        /// <summary>
        /// Wraps the result of an execution of PowerShell to send back through
        /// asynchronous calls.
        /// </summary>
        private class PowerShellResult
        {
            public PowerShellResult(
                Collection<PSObject> output,
                PSDataCollection<ErrorRecord> errors,
                bool hasErrors)
            {
                Output = output;
                Errors = errors;
                HasErrors = hasErrors;
            }

            public Collection<PSObject> Output { get; }

            public PSDataCollection<ErrorRecord> Errors { get; }

            public bool HasErrors { get; }
        }
    }
}
