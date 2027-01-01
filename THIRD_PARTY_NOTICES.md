# Third-party notices

AgentTrail (https://github.com/sodiumsun/agenttrail), reference revision 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97, copyright (c) 2026 Kelly Sun, MIT license, was used for functional research and comparison. This repository contains none of its source or brand assets. See docs/research/agenttrail/implementation-mapping.md. Code that is reused or translated later must keep the complete MIT notice and name its source.

The programs contain the .NET runtime and these direct dependencies:

| Component | Licence |
|---|---|
| Microsoft.Data.Sqlite, Microsoft.CodeAnalysis.CSharp, .NET and ASP.NET Core | MIT |
| SQLitePCLRaw | Apache-2.0 |
| SQLite | Public domain |
| ModelContextProtocol.Core | Apache-2.0 |
| Photino.NET and Photino.Native, in the desktop program only | Apache-2.0 |
| React, React DOM, React Flow (@xyflow/react), @microsoft/signalr | MIT |

Each package contains `THIRD_PARTY_LICENSES.txt`, which `eng/licenses.mjs` creates from the exact packages in it, with the transitive ones. The build stops when a package states no licence.
