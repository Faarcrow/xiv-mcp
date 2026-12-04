# XIV MCP: branch feat/v4

A Dalamud plugin that runs an MCP server inside the FFXIV client. `feat/v4` is a long-running working branch on top of
upstream `master`: everything is built here first and split into separate upstream pull requests only at the end.
Read `AGENTS.local.md` too when it exists (machine setup and personal rules, kept out of git).

## Branch rules
- All work lands on `feat/v4`, small upstream-worthy fixes included: no side branch per fix.
- One commit per change, one-line message `<Area>: <what changed and why>` (`Market: ...`, `Travel: ...`, `Guide: ...`),
  no body. Fixes are new commits, never amends or rebases: the split picks commits by area.
- Upstream comes in by merging `upstream/master` into `feat/v4` (as in the 0.3.0.154 merge), never by rebasing.

## Design rules
- Hand a job to another plugin only when doing it well is a project of its own, and use one plugin per job: quests and
  allied societies = Questionable 16 (IPC only; minimum in `QuestionableVersion.Required`), every move including in-zone
  walks = MappingTheRealm, fishing and hunting = WahTools, gathering = Gather & Chill, custom deliveries = Satisfier,
  duties = AutoDuty, crafting = Artisan, inn rooms, houses and world visits = Lifestream. Plain game actions stay built
  in: shops and buying (one buyer for every shop, vendors from the game's shop sheets), menus, equipping, talking, game data.
- No legacy: once a plugin path passes in game, delete XIV MCP's own implementation instead of keeping it as a fallback.
- Where XIV MCP steps in for a plugin's gap, declare it in `XivMcp.Core/Integrations/Workarounds.cs` with the plugin
  version checked, and return the `WorkaroundLog` report as `workarounds`. Bugs in a plugin go to its author, not into
  workarounds.
- Never change the player's own plugin settings or profiles; XIV MCP's own, clearly named Questionable profile over IPC is
  fine. Player decisions (spending, story choices, how to pay) go through the in-game approval window, never tool arguments.
- XIV MCP is MIT: copy nothing from Questionable, WahTools, Gather & Chill (GPL/AGPL) or MappingTheRealm, Satisfier,
  Lifestream, Stylist, Saucy (no license); read them for IPC signatures and behaviour only. Their IPC shapes change
  between releases: check against the version the player runs (a wrong shape fails like "2 != 4").
- The plugin has no NuGet dependencies beyond the Dalamud SDK: write small algorithms in Core (a 13 MB solver library
  was rejected next to the 4 MB plugin).
- Don't encode a game rule seen neither in game nor in the game data.

## Build and test
- `dotnet build XivMcp.slnx` (.NET 10). The plugin project needs Dalamud in `%APPDATA%\XIVLauncher\addon\Hooks\dev`;
  Core and Tests don't.
- `dotnet test --project XivMcp.Tests/XivMcp.Tests.csproj` (about 1,600 tests, seconds). One class or one test: add
  `--filter-class XivMcp.Tests.GuideTests` or `--filter-method <full name>` (xUnit v3 on Microsoft.Testing.Platform, so
  VSTest's `--filter` doesn't apply).
- Expected texts use `1,000`-style numbers: under another number format set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, or
  9 tests fail.
- CI (`.github/workflows/test.yml`, windows-latest): `dotnet test XivMcp.Tests -c Release`, then a Release build of
  `XivMcp/XivMcp.csproj`.

## Changing tools
- Start from "Adding a tool" and "Writing for players" in `docs-site/content/docs/developer/contributing/index.mdx`.
  Game-free logic goes in `XivMcp.Core` with a test; `XivMcp` only reads the game, clicks windows and draws UI.
- A tool change updates, in the same commit: its summary in `XivMcp.Core/Mcp/ToolSummaries.cs`, its page under
  `docs-site/content/docs/user/features/`, and its guide topic in `XivMcp.Core/Guide/Topics/`.
  `docs-site/content/docs/user/tools.mdx` and `plugins.mdx` are generated (gitignored).
- Guide: the topics (front matter `id`, `title`, `when`, `tools` = 1-4 starting tools) and `Guide/instructions.md` generate
  the server instructions per session (naming only tools that session lists), `get_guide`, and the skill files the Connect
  tab installs. `GuideTests`: every backticked tool exists, topic body <= 2,600 chars, instructions <= 3,600 (Claude Code
  cuts at 4,096), no em dashes.
- Descriptions: line 1 says what the tool does in player words, at most 120 characters, then `\n` and the details
  (arguments, limits, refusals). Apps' tool search mostly sees line 1. What to call before or after belongs in the guide
  topic, not the description. Never rename a tool: saved per-tool permissions are keyed by name.
- Summaries (tested): at most 100 chars, one sentence ending in ".", no contractions, no snake_case names, no names of the
  plugins doing the work.

## Testing in game
- Dalamud reloads the dev plugin when `XivMcp.dll` changes, and a running job comes back paused. A Core-only change leaves
  `XivMcp.dll` as it was: touch it to reload.
- Buying without spending (development build, "Developer tools" ticked in /xivmcp): `rehearse_buy_item` runs `buy_item` up
  to the purchase and closes the shop; `buy_from_market_board`'s `dev_vanish_first_listing` tests re-planning.
