<p align="center">
  <img src="ui/favicon.svg" width="88" alt="Optimus logo">
</p>

<h1 align="center">Optimus</h1>

<p align="center">
  <b>An IT person for your Windows PC.</b><br>
  Optimus checks your PC, explains what it finds in plain words, and fixes things only after you approve them.
</p>

<p align="center">
  <a href="../../releases"><img src="https://img.shields.io/github/v/release/D3K1D/Optimus?include_prereleases&label=release" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/.NET-10-512BD4" alt=".NET 10">
</p>

<p align="center">
  <a href="#try-it">Try it</a> ·
  <a href="#what-you-can-do">What you can do</a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="#safety-and-privacy">Safety and privacy</a> ·
  <a href="#build-from-source">Build from source</a>
</p>

<p align="center">
  <img src="docs/media/scan.gif" width="800" alt="First run: choose an AI, say how you use your PC, and Optimus checks it. The first cards appear with Yes, No and Later">
</p>

## What is Optimus?

Optimus is a free Windows app for anyone who has problems with their PC and wants them fixed safely and reliably, the way a professional IT consultant would. If you'd rather not change things on your PC yourself, Optimus can guide you through the fix step by step, or do it for you.

It checks your PC's security, performance, storage, privacy and startup apps, and gives you a short list of suggestions based on what you use your PC for.

You can connect an AI you already pay for (Claude or ChatGPT) or use an API key. The AI looks into your problem, answers your questions in the app, and lays out each fix as a checklist you can read before anything runs. Without an AI, Optimus still scans your PC and fixes things from its own list of safe changes.

**Nothing changes on your PC until you approve it,** and most changes come with an **Undo** button.

## Try it

1. Download the newest `.msi` from [Releases](../../releases) and open it. You need Windows 10 or 11, 64-bit.
2. If Windows shows "Windows protected your PC", choose **More info → Run anyway**. The installer isn't signed yet.
3. Follow the setup screens and approve the one administrator prompt. Leave **Launch Optimus** ticked on the last screen.
4. In Optimus, pick your AI (or **Local only**), answer three short questions, and let the first scan run. Your suggestions appear when it finishes.

Optimus includes everything it needs. Its screens use Microsoft Edge WebView2, which Windows already has; if it's missing, the installer links to it.

> [!IMPORTANT]
> **The newest releases are test builds.** They're marked *Pre-release*, their source is on the [`dev`](../../tree/dev) branch, and they haven't changed a real PC before. Make a Windows restore point before you try them: open Start, type **Create a restore point**, and choose **Create**. This `main` branch holds the source of the last stable build, [0.8.0](../../releases/tag/v0.8.0), which doesn't have every feature shown here.

## What you can do

**Answer a few questions.** Suggestions arrive as cards, one at a time. Most ask one plain question, such as whether to turn something off, and you answer **Yes**, **No** or **Later**. Cards that only report something have **Got it**. You can also hide a card, or tell Optimus you set something up on purpose so it stops asking.

**Fix a suggestion for you.** Cards Optimus can fix have **Fix for me**. The AI investigates with read-only commands, which you can watch on the card, and then shows its fix as a checklist. Each step says what it does, whether it can be undone, and what it touches, such as the registry. Untick anything you don't want, then run it. When it's done you can undo single steps or **Undo all**.

<p align="center">
  <img src="docs/media/fix.gif" width="800" alt="Fix for me: the AI looks around with two read-only commands, proposes a three-step checklist, and after you approve, each step is verified and can be undone">
</p>

**Ask about your PC.** Type a question in your own words, such as "My laptop fan gets really loud on battery". The AI checks your report, takes fresh measurements, and answers with links to the evidence. If a change would help, it appears below the answer for you to approve. Afterwards Optimus reads the setting back from Windows to confirm it worked.

<p align="center">
  <img src="docs/media/ask.gif" width="800" alt="Asking about a loud fan: Optimus measures CPU use, suggests the Balanced power plan, and reads the change back from Windows after you approve">
</p>

**And more:**

- **Clean up space.** See the biggest folders and files, send them to the Recycle Bin with a way to put them back, or run a program's own uninstaller.
- **Cards the AI makes.** For problems Optimus has no card for, the AI can make one that explains the problem or guides you through the fix, with buttons that open the right Windows tool.
- **Benchmark.** From the **Scan** button, a 2-minute test of your CPU, GPU, memory and disk, compared with your last run.
- **Full report.** Every finding with its evidence, plus anything that couldn't be checked.

<p align="center">
  <img src="docs/media/report.png" width="800" alt="The report: findings grouped by category, each with a one-line explanation and the check it came from">
</p>

## How it works

### 1. Choose an AI, and what it may do

The first screen asks which AI to use. Optimus works with the plan you already have:

- **Claude:** Optimus finds Claude Code on your PC and checks that you're signed in.
- **ChatGPT:** you sign in to your ChatGPT plan in your browser.
- **API key:** an Anthropic or OpenAI key, stored encrypted for your Windows account.
- **Local only:** no AI. Scans, suggestions and safe changes still work.

The next screen sets what the AI may see and do. Read-only commands and changes you approve are on by default. Administrator rights, online lookups and real app names are off until you switch them on. You can change these later from the AI button at the top right.

<p align="center">
  <img src="docs/media/choose-ai.png" width="49%" alt="Choose your AI: Claude, ChatGPT, API key or Local only">
  <img src="docs/media/permissions.png" width="49%" alt="What can Claude do: switches for what the AI may see and do">
</p>

With Claude Code, **Also use in Claude Code's window** lets you use Optimus from a Claude Code session too, with the same permissions.

### 2. Scan

One click checks security, performance, storage, privacy, diagnostics and startup. Optimus compares the results with your last scan and turns them into suggestion cards. If you connected an AI, it reads the report and adds a short first look.

### 3. Fix, check, undo

Every change goes through the same steps:

1. **You see the plan first:** the exact steps, their trade-offs, and whether each can be undone.
2. **You approve it.** Steps that need administrator rights trigger one Windows prompt for the whole plan, then Optimus's own window lists every step again. Optimus can make a restore point first.
3. **Optimus runs it and checks it.** Changes from Optimus's own list are read back from Windows. For command steps, Optimus reports whether each command finished, and the AI can run a read-only check afterwards.
4. **You can undo it.** Undo is offered where Windows allows it. A journal keeps a record of what ran.

## Safety and privacy

- **Read-only means read-only.** Commands the AI runs on its own must pass a read-only check first. Anything that changes your PC becomes a checklist step that you approve.
- **Risky steps are marked in red.** Before you approve, a red badge explains each risky step in one line:
  - **Runs a program from the internet:** the step downloads a program and runs it straight away.
  - **Starts on its own:** the step makes something start with Windows or at sign-in.
  - **Unknown change:** Optimus doesn't know the command, and it changes something.

  Permanently deleting files, restarting and switching off protection (like the firewall or antivirus) also need a separate confirmation.
- **Windows asks you too.** Before an AI app connects to Optimus, a Windows Yes/No box shows the pairing code, so another program can't connect on its own. Steps that need administrator rights get one Windows prompt per plan.
- **Hardware tuning stays blocked.** Optimus never changes voltages, clock speeds or fan curves. It can explain them, nothing more.
- **Your details stay on your PC.** Before anything is stored or sent to an AI, Optimus replaces your user name, PC name and serial numbers with placeholders, and removes passwords and keys. Wi-Fi names and IP addresses are shared when the AI runs network checks. Unless you allow app names, the AI sees labels like "App A".
- **You can stop at any time.** A running plan has **Stop after this step**, and the AI's work on a card has **Stop**.

<p align="center">
  <img src="docs/media/safety.png" width="800" alt="A plan step marked in red: Runs a program from the internet, with a one-line reason, before you approve it">
</p>

## More detail

### Test builds and reporting problems

Pre-release builds come with a test checklist (`Test-checklist-<version>.md` on the release page) that lists what to try, riskiest first. To report a problem, click the Optimus logo at the top left and choose **Report a problem**. It builds a report without your names, paths or findings, shows you exactly what will be sent, and opens a prefilled GitHub issue.

For more detail, the release also includes `Optimus-test-mode.cmd`. It switches on a developer log at `%LOCALAPPDATA%\OptimizationTool\logs\dev.log`. The normal logs are in the same folder: `host.log` for the part that runs scans and changes (with your user name, folder and PC name replaced by placeholders) and `desktop.log` for the app window.

### How Optimus is built

Optimus is a C# (.NET 10) app with a web-style interface. The parts, in the order a click travels through them:

| Part | Folder | What it does |
| --- | --- | --- |
| Interface | `ui/` | The screens, written in plain JavaScript with React. The same files run in the app and in a browser demo. |
| Desktop window | `src/Desktop` | The app window (WinForms with WebView2). It shows `ui/` and starts the backend. |
| Backend | `src/Host`, `src/Engine` | A process that runs as you, without administrator rights. The window talks to it over a local named pipe. It runs scans, rules, reports, AI tasks and changes, and stores them in a local database. |
| Windows access | `src/Windows` | Reads Windows (security, storage, sensors, reliability) and carries out approved changes and commands. |
| Administrator helper | `src/Broker` | A separate program that starts only after the Windows administrator prompt, and only from the installed copy in a folder that only administrators can change. It shows its own window with every step before it runs them. |
| AI connections | `src/Providers`, `src/Mcp` | Connections to Claude, ChatGPT and API keys, and the bridge that lets Claude Code use Optimus's tools. |
| Benchmark | `src/Bench` | The CPU, GPU, memory and disk tests. |

Your data stays in `%LOCALAPPDATA%\OptimizationTool`, readable only by your account and Windows itself.

## Build from source

You only need this if you want to change Optimus. Install the .NET 10 SDK (the version is in `global.json`) and Node.js for the interface tests, then run:

```
dotnet build OptimizationTool.slnx
dotnet test OptimizationTool.slnx --filter "Category!=Live"
node --test ui/tests/
```

`Category!=Live` skips the tests that read your real PC.

- **Browser demo:** run `node ui/tools/serve.mjs` and open the address it prints. The full interface runs with a simulated PC and AI, so nothing on your PC is read or changed. The screenshots and GIFs in this README come from it.
- **Installer:** run `powershell -ExecutionPolicy Bypass -File packaging\build-installer.ps1`. It uses the WiX toolset; accepting the WiX license is up to you.

## License

MIT. Notices for the bundled React and Geist fonts are in `ui/vendor/`.
