# PSES patches

| Commit subject | Purpose | Kind | Upstream PR |
|---|---|---|---|
| Package the bundled Editor Services host | Ship the module and consumer build targets together | build | — |
| Build: target one framework, without net462 | Keep the Core build and matching dependency locks | build | — |
| Build: produce reference assemblies and flow PSES from Hosting | Expose transitive compile references | build | — |
| Build: SDK 10 with analyzers off | Build legacy sources with the host SDK | build | — |
| Build: restore from nuget.org only | Remove upstream CI feed configuration | build | — |
| Throttle the idle no-op loop | Sleep between idle polls | performance | — |
| Null-safe completion results | Handle missing completion matches | fix | — |
| Workspace over the pspath script provider | Read and enumerate provider scripts | seam | — |
| Run workspace PSCommands on the pipeline thread | Respect runspace thread affinity | fix | — |
| Breakpoint debugging when PSES is hosted in-process | Stop at the runtime script path and prioritize debug frames | fix | — |
| Immy variable scopes in the debug adapter | Expose host variables during debugging | seam | — |
| Analyze in the host's session state with a lookup pool | Reuse startup state and cancel diagnostics before disposal | seam | — |
| End the session when input ends, and dispose analysis on exit | Release pools on EOF and failed shutdown | fix | — |
| Port DebugServiceTests to this fork's debugger | Exercise hosted debugger APIs | test | — |
| Carry pending diagnostics over when a newer request cancels them | Analyze files whose delayed run a newer request cancelled | fix | — |
| Publish diagnostics only from the run that owns the file | Drop outdated, closed-file and superseded analysis results | fix | — |
