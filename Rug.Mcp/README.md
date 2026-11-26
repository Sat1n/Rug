---
id: rug_mcp
type: logic_node
inputs: [rug_ui_core]
outputs: []
tags: [mcp, stdio, inspection]
---

# Rug.Mcp (L2)

The host supplies an [inspection source and immutable grant](../Rug.UI.Core/Models/InspectionQueries.cs#class:InspectionAccess)
to an [InspectionSession](InspectionSession.cs#class:InspectionSession).
[InspectionStdio](InspectionStdio.cs#class:InspectionStdio) serves that grant
using the official MCP C# SDK. The module has no WinUI or Native reference.

- [InspectionTools](InspectionTools.cs#class:InspectionTools) publishes the
  input/output schemas for the three read-only tools.
- [InspectionSession](InspectionSession.cs#class:InspectionSession) enforces
  exact installation/run visibility, detached snapshot pagination, query
  deadlines and actual-work ownership.
- [BoundedStdio](InspectionStdio.cs#class:BoundedStdio) limits wire framing and
  delegates message negotiation and dispatch to the SDK.

See the [4B-01 contract, example and acceptance](../docs/phase4/4B-01.md).

[4B-02A](../docs/phase4/4B-02A.md) adds a Windows-only
[pipe host](InspectionPipeHost.cs#class:InspectionPipeHost) with one-shot grants
and an independent [stdio relay executable](../Rug.Mcp.Relay/Program.cs).
Protocol and membership checks stay in the host's existing session. The
WinUI composition in [4B-02B](../docs/phase4/4B-02B.md) creates endpoints
only after an explicit scoped grant in Settings.
[4B-02C](../docs/phase4/4B-02C.md) exercises that composition with a separate
MCP Inspector 2.13.0 `mcpdo` client: installation and exact scopes over two
windowless runs, revoke/reconnect and natural shutdown. It adds no production
surface.
