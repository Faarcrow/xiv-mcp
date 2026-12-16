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
  duties = AutoDuty, crafting = Artisan, world visits in the region = MappingTheRealm too (its VisitWorld), inn rooms, houses
  and Data Center Travel to another region = Lifestream. Plain game actions stay built
  in: shops and buying (one buyer for every shop, vendors from the game's shop sheets), menus, equipping, talking, game data.
- No legacy: once a plugin path passes in game, delete XIV MCP's own implementation instead of keeping it as a fallback.
- Where XIV MCP steps in for a plugin's gap, declare it in `XivMcp.Core/Integrations/Workarounds.cs` with the plugin
  version checked, and return the `WorkaroundLog` report as `workarounds`. Bugs in a plugin go to its author, not into
  workarounds.
- Never change the player's own plugin settings or profiles; XIV MCP's own, clearly named Questionable profile over IPC is
  fine. Player decisions (spending, story choices, how to pay) go through the in-game approval window, never tool arguments:
  an `ApprovalPrompt` (title as a question; numbers in Facts or a table, not in sentences; IfApproved/IfDeclined only for what
  the title, facts and buttons don't already say, such as a side effect or what declining leaves behind) to `Consent.Ask`,
  then `OrThrow` with what was left undone. Never name the asker in the parts: the window does. Custom button labels are
  short verb phrases ("Stay on Odin"); what they involve goes in the title, which wraps. Amounts in one window are totals
  unless labelled per unit; gil through `PromptText.Gil`. Per-row details (ages, sources) are table columns, not sentences.
  Try a new or changed window with `preview_approval` (dev builds, Developer tools on) before wiring it into a tool.
- XIV MCP is MIT: copy nothing from Questionable, WahTools, Gather & Chill (GPL/AGPL) or MappingTheRealm, Satisfier,
  Lifestream, Stylist, Saucy (no license); read them for IPC signatures and behaviour only. Their IPC shapes change
  between releases: check against the version the player runs (a wrong shape fails like "2 != 4").
- The plugin has no NuGet dependencies beyond the Dalamud SDK: write small algorithms in Core (a 13 MB solver library
  was rejected next to the 4 MB plugin).
- Don't encode a game rule seen neither in game nor in the game data.
- Numbers, dates and times: text the player reads follows the game, never Windows' region (`XivMcp.Locale.GameLocale`:
  `GameLocale.Current` for prompts, `PromptText.Number`/`Gil`; XIV MCP's windows draw with its culture, so "N0", "t", "g"
  there follow it). Text for the assistant (messages, notes, errors in results) follows one fixed convention
  (`XivMcp.Locale.ResultText`): the gate runs every tool call in it, and moments in text go through `ResultText.Time` (ISO 8601
  with the offset; a bare "16:00" doesn't say UTC or local). Values in a result's JSON stay numbers and dates.
- Nothing may work only in the English client. Game things are told apart by row id (jobs as ClassJob rows, objects by
  base id); text is for showing. Text matched against what the game shows comes from the game's sheets in the client's
  language (Addon rows via `GameWindows.Texts`, a talk's dialogue line by key via `Excel.DialogueLine`, a shop's own name),
  or from the English sheet used as a key; never typed into the code. Numbers in windows: digits only
  (`GameWindows.Number`; separators differ by language); numbers in game messages: by the message's template
  (`Ui.MessageTemplate`). Test such code with the real German, French and Japanese texts.

## Build and test
- `dotnet build XivMcp.slnx` (.NET 10). The plugin project needs Dalamud in `%APPDATA%\XIVLauncher\addon\Hooks\dev`;
  Core and Tests don't.
- `dotnet test --project XivMcp.Tests/XivMcp.Tests.csproj` (about 1,900 tests, seconds). One class or one test: add
  `--filter-class XivMcp.Tests.GuideTests` or `--filter-method <full name>` (exact names). VSTest's
  `--filter FullyQualifiedName~GuideTests` works too but matches substrings (it also runs PluginGuideTests).
- The test run uses `ResultText`'s culture as the gate does for tool calls (`XivMcp.Tests/TestCulture.cs`), so the tests pass
  under any Windows region.
- CI (`.github/workflows/test.yml`, windows-latest): `dotnet test XivMcp.Tests -c Release`, then a Release build of
  `XivMcp/XivMcp.csproj`.

## Changing tools
How assistants find tools (researched 2026-12, plan subjects S34-S40): every AI app hides MCP tools behind its own search.
Up front the model sees the server instructions (Codex: only their first line), the tool names, and at most each
description's first line (opencode's catalog); then it searches by keyword, where the name weighs most and a long
description ranks lower. Claude Desktop's chat ignores the instructions, so `get_game_status` points to `get_guide`.
- Start from "Adding a tool", "Writing for players" and "Writing for the assistant" in
  `docs-site/content/docs/developer/contributing/index.mdx`. Game-free logic goes in `XivMcp.Core` with a test; `XivMcp`
  only reads the game, clicks windows and draws UI.
- One tool list for every app and every moment: no `find_tools`/`call_tool` gateway (it hides tools from the apps' own
  search and per-tool approvals; Sentry removed theirs), no tool groups switched on mid-session (MCP 2026-07-28 forbids
  tools/list changing as a side effect of calls), no per-app tools, no MCP prompts as guidance. Per-app differences live in
  `XivMcp.Core/Guide/ClientApp.cs` (`ClientApps`, from initialize's clientInfo.name): the instructions' waiting advice and
  how long a call may wait. Never use the app's name for permissions.
- A new tool only when it can't be a parameter of an existing one: same kind of action, same module, same read or write
  access = a parameter. Name it verb first in a player's words (`get_item_uses`): the name weighs most in search, and saved per-tool
  permissions and AI apps' allow-lists are keyed by it (renaming: see below).
- A tool change updates, in the same commit: its summary in `XivMcp.Core/Mcp/ToolSummaries.cs`, its page under
  `docs-site/content/docs/user/features/`, and its guide topic in `XivMcp.Core/Guide/Topics/`.
  `docs-site/content/docs/user/tools.mdx` and `plugins.mdx` are generated (gitignored).
- Guide: the topics (front matter `id`, `title`, `when`, `tools` = 1-4 starting tools, all named in the instructions'
  routing line) and `Guide/instructions.md` generate the server instructions per session (naming only tools that session
  lists), `get_guide`, and the skill files the Connect tab installs. A new topic also goes in `AssistantGuide.Order`.
  Backticks only around tool names, parameters in 'quotes'. `GuideTests`: every backticked tool exists, topic body <= 2,600
  chars, instructions <= 3,600 (Claude Code cuts at 4,096) with a first line <= 250 (all Codex shows), no em dashes.
- Descriptions: line 1 says what the tool does in player words, at most 120 characters, ending in a period, then `\n` and
  the details (arguments, limits, refusals, costs, what the game asks the player, the /xivmcp module). At most 1,500
  characters, no em dashes. What to call before or after belongs in the guide topic, not the description. A tool that
  starts a job says "Watch it with wait_for_job." and returns `next = $"wait_for_job id={job.Id}"`, never polling advice.
  `ToolDescriptionTests` checks this from the source (tools made in a loop over tuples are not scanned). Renames and merges
  are v4 work, only when asked for: add the old name to `XivMcp.Core/Mcp/ToolRenames.cs`, which moves saved per-tool settings and job
  steps to the new name; AI apps' own allow-lists keep the old name, so the PR says so.
- A direct call that waits takes its default and maximum from `ClientApps.Waiting` (Copilot CLI gives up after 30 s, Codex
  60 s, Claude Desktop 240 s; Claude Code moves calls past 2 min to the background); longer work is a job step.
- Results: page long lists (limit, offset, total, how many left out), keep them well under 25k tokens (Claude Code warns at
  10k, saves text over 50,000 characters to a file), and let errors say what to do next.
- `McpTool.AlwaysLoaded` (tools Claude Code keeps loaded instead of searching): 1-5, tested; each one costs every request.
- The server speaks MCP 2025-11-25 (initialize, sessions) and 2026-07-28 (stateless, `McpServer.Modern.cs`) on one address,
  chosen per request by the modern `_meta`, never from initialize. A new method answers on both paths; 2026 results carry
  `resultType` and, for lists and reads, `ttlMs`/`cacheScope`. Long waits become MCP tasks only for apps that declare the
  tasks extension on that request (`ToolArgs.AsTask`); everyone else gets the plain answer. `bridge.js` carries both.
- Summaries (tested): at most 100 chars, one sentence ending in ".", no contractions, no snake_case names, no names of the
  plugins doing the work.

## Connect tab
- Apps are set up from the catalogue in `XivMcp.Core/Connect/AppSetups.cs`: per app, its project and all-projects files on
  Windows, WSL and Wine hosts (`AppHost`), the entry's shape, and its skill folders. A new app goes there with tests; check
  its paths and quirks against neon-solutions/add-mcp (src/agents.ts) and vercel-labs/skills (src/agents/definitions.ts),
  read only.
- One project is the default (close to 200 tools in every session otherwise). Files are edited in place (`JsoncEdit`, TOML
  line by line; only LM Studio's Bionic list, which Bionic writes itself, is rewritten whole), the previous file goes to the
  plugin's backups folder, and an `ffxiv` entry XIV MCP did not write is never changed. Every app but Claude Desktop (an
  extension) goes through this one writer (`AppInstaller.SetUp`/`Remove`).
- Apps in WSL (NAT) start bridge.js on Windows with `--settings`, so their entry holds no token; Node.js on Windows is needed
  only for that. Setups are remembered in `Configuration.Setups` and changed on the framework thread.
- Nothing XIV MCP does may start WSL: a distro's files are touched only while it runs (`WslState`, from `wsl.exe --list
  --running`; `HostChoice.Host` is null for a stopped distro). Registry reads, file reads and writes, and process starts for the
  tab happen off the framework thread (`ConfigWindow.Gather`, `Act`); Draw only reads what they found.
- The bridge tells the server where a WSL app runs (`ClientPlace`: distro and folder, from its working folder), so Your
  setups puts a live session on its own row. Display only, like the app's name: never for permissions.

## Testing in game
- Dalamud reloads the dev plugin when `XivMcp.dll` changes, and a running job comes back paused. A Core-only change leaves
  `XivMcp.dll` as it was: touch it to reload.
- Buying without spending (development build, "Developer tools" ticked in /xivmcp): `rehearse_buy_item` runs `buy_item` up
  to the purchase and closes the shop; `buy_from_market_board`'s `dev_vanish_first_listing` tests re-planning.
