# App logos

Logos of the AI apps the Connect tab sets up, shown next to their names (the same on every PC, and under Wine).

| File | App | Source |
|---|---|---|
| `grok.svg` | Grok (xAI) | [LobeHub Icons](https://github.com/lobehub/lobe-icons) 1.95.1, MIT |
| `copilot.svg` | GitHub Copilot | LobeHub Icons 1.95.1, MIT |
| `cursor.svg` | Cursor | LobeHub Icons 1.95.1, MIT |
| `opencode.svg` | OpenCode | LobeHub Icons 1.107.0, MIT |
| `claude.svg` | Claude (Claude Code, Claude Desktop) | LobeHub Icons 1.107.0, MIT |
| `codex.svg` | OpenAI (ChatGPT, Codex) | LobeHub Icons 1.107.0 (`openai.svg`), MIT |
| `lmstudio.svg` | LM Studio | LobeHub Icons 1.107.0, MIT |
| `vscode.svg` | Visual Studio Code | [Codicons](https://github.com/microsoft/vscode-codicons) 0.0.46-24 (`vscode.svg`), CC BY 4.0 |

The logos are trademarks of their owners and are used only to name the app a button connects to.

The plugin uses 64 px PNGs of them in the UI's text colour (`XivMcp/images/apps/`), rendered with [resvg](https://github.com/yisibl/resvg-js):

```js
const svg = fs.readFileSync("branding/apps/grok.svg", "utf8").replace(/currentColor/g, "#E6EDF3");
fs.writeFileSync("XivMcp/images/apps/grok.png", new Resvg(svg, { fitTo: { mode: "width", value: 64 } }).render().asPng());
```
