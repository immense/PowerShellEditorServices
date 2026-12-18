// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO;
using System.Management.Automation.Runspaces;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.PowerShell.EditorServices.Server;
using Microsoft.PowerShell.EditorServices.Services.Analysis;
using Xunit;

namespace Microsoft.PowerShell.EditorServices.Test.Services
{
    public class AnalysisSessionTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void DetectsLookupSupportPerCommand(bool analyzer, bool formatter)
        {
            InitialSessionState state = InitialSessionState.CreateDefault2();
            state.Commands.Add(new SessionStateFunctionEntry("Invoke-ScriptAnalyzer", analyzer ? "param($CommandLookupPool)" : "param()"));
            state.Commands.Add(new SessionStateFunctionEntry("Invoke-Formatter", formatter ? "param($CommandLookupPool)" : "param()"));
            using RunspacePool pool = RunspaceFactory.CreateRunspacePool(state);
            pool.Open();

            var commands = PssaCmdletAnalysisEngine.GetLookupCommands(pool);
            Assert.Equal(analyzer, commands.Contains("Invoke-ScriptAnalyzer"));
            Assert.Equal(formatter, commands.Contains("Invoke-Formatter"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PipeClosureDisposesAnalysisWithoutExit(bool brokenPipe)
        {
            using SessionInput input = new(brokenPipe ? new BrokenPipe() : new MemoryStream());
            using RunspacePool pool = RunspaceFactory.CreateRunspacePool();
            pool.Open();
            TaskCompletionSource<bool> exit = new();
            Task shutdown = PsesLanguageServer.WaitForSessionEndAsync(exit.Task, input, pool.Dispose);
            byte[] buffer = new byte[1];
            if (brokenPipe)
            {
                await Assert.ThrowsAsync<IOException>(() => input.ReadAsync(buffer, 0, 1, CancellationToken.None));
            }
            else
            {
                await input.ReadAsync(buffer, 0, 0, CancellationToken.None);
                Assert.False(input.Ended.IsCompleted);
                Assert.Equal(0, await input.ReadAsync(buffer, 0, 1, CancellationToken.None));
            }

            Assert.Same(shutdown, await Task.WhenAny(shutdown, Task.Delay(5000)));
            await shutdown;
            Assert.False(exit.Task.IsCompleted);
            Assert.Equal(RunspacePoolState.Closed, pool.RunspacePoolStateInfo.State);
        }

        private sealed class BrokenPipe : MemoryStream
        {
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => Task.FromException<int>(new IOException());
        }
    }
}
