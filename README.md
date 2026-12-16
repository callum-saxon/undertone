# Undertone

A meeting assistant for Windows and Mac that runs on your own computer. Press a shortcut and it records the meeting, online or in the room. While people talk it suggests answers to questions they ask, using what you have told it about your company, and explains jargon in plain English. When you stop, it writes the notes and an action plan, and adds them to your company's shared context.

It is made for teams that want meeting notes without sending recordings to a cloud service: by default the speech model, the voice model and the AI all run locally, with no account and no API key.

- **One shortcut to record**, from any app. A small pill shows it is recording.
- **Online or in person.** Online hears your microphone ("Me") and the call's sound ("Them") from Teams, Zoom, Meet or a browser call. In person hears the room.
- **Runs on its own AI model, on your computer.** No account, no API key, and nothing leaves the computer. Claude, or your own model server, can be chosen instead.
- **Live answers.** When someone asks a question, a card shows one sentence you could say, a few supporting points and anything to check first. You can also ask your own.
- **Plain-English explanations** of jargon from outside your field, like "EBITDA", "SOW" or "RAG", and how it relates to your company's work.
- **Tells voices apart** by how each person sounds, and labels them Speaker 1, Speaker 2 and so on.
- **Notes and an action plan** after the meeting, saved as plain files, and added to the company context so the next meeting, and any other tool that reads that context, knows what was said.

## What you need

| | Windows | Mac |
|---|---|---|
| System | Windows 10 or 11, Intel/AMD or Arm | macOS 26 (Tahoe) or later, Apple silicon |
| Memory | 16 GB recommended for the standard AI model (32 GB for the large one) | Same |
| Downloaded by the app, once | AI model (2.5 GB), speech model (190 MB), voice model (27 MB) | AI model (2.5 GB) and voice model (27 MB); macOS downloads its own speech model |

Nothing else is needed. A [Claude API key](https://console.anthropic.com/settings/keys) is optional (see [Choosing the AI](#choosing-the-ai)).

## Install

Download the latest build from the repository's **Releases** page ("Latest build"), or from the **Artifacts** of a Mac or Windows run under **Actions**.

### Windows

1. Download `Undertone-Windows-x64-….zip`, or `…-arm64-….zip` for an Arm laptop (Snapdragon or NVIDIA). Not sure? Settings > System > About > System type.
2. Right-click the zip, **Extract All**, and move the folder somewhere permanent, such as `Documents\Undertone app`.
3. Open **Undertone.exe**. The app is not signed, so Windows may say it protected your PC: press **More info**, then **Run anyway** (once).

Undertone lives in the system tray (the ^ by the clock). Pin it to the taskbar from there if you like.

### Mac

Unzip `Undertone-….zip` and drag **Undertone** into Applications. The app is not notarised by Apple, so the first time: open it, press **Done**, then open **System Settings > Privacy & Security** and press **Open Anyway**. It lives in the menu bar (the waveform icon).

## First run

Settings opens on **Get started**:

1. **About you.** Your name lets it notice when a question is addressed to you.
2. **AI.** Undertone's own model starts downloading by itself (2.5 GB, once). A meeting started before it finishes is still recorded, without live answers, and its notes can be written once the model is in. To use Claude instead, open the AI tab (below).
3. **Speech model.** Windows downloads it by itself; the Mac uses Apple's.
4. **Mac only: permissions.** Allow the microphone, and Screen & System Audio Recording for online meetings (then quit and reopen Undertone). On Windows nothing needs allowing unless microphone access is switched off for desktop apps (Settings > Privacy & security > Microphone).
5. **Company context.** Point it at your company's shared context folder: see [Connect it to your main company context](#connect-it-to-your-main-company-context).

## Using it

| Windows | Mac | What it does |
|---|---|---|
| Ctrl+Alt+R | ⌃⌥R | Start recording (the kind you used last), or stop and write the notes |
| Ctrl+Alt+A | ⌃⌥A | Answer the last question now |
| Ctrl+Alt+H | ⌃⌥H | Show or hide the live panel |

They work from any app, even a full-screen call, and can be changed in Settings, under Shortcuts. The tray or menu bar icon also starts online or in-person meetings and opens recent ones.

**During the meeting** the live panel sits at the side of the screen, newest card first. A **blue** card is an answer: the large line is what you could say, the points back it up, the grey line is anything to check. A **pink** card explains a word. The ask box takes your own question. The transcript shows each voice in its own colour. The pill and panel are hidden from screen sharing by default; most apps respect this, but check once with a test call.

**After the meeting** the notes window opens and the notes are written (a few seconds with Claude, a minute or two with the built-in model). Each meeting gets its own folder in `Documents\Undertone\Meetings` (Windows) or `~/Documents/Undertone/Meetings` (Mac), with `notes.md`, `transcript.md` and `meeting.json`, plus the audio if "Keep a copy of the audio" is on. A copy of the notes also goes into the company context (next section).

## Connect it to your main company context

Whichever AI you use, Undertone's own model, Claude or your own server, it only knows what is in one folder: the **context folder**. It should be the same folder your company's other systems and AI tools use for their context, not a private copy. Then Undertone answers from the company's real, current knowledge, and what happens in meetings flows back to everything else.

In practice that means pointing Undertone at your company's shared context, for example a folder synced from OneDrive, SharePoint or Google Drive, or a checked-out Git repository of the team's notes. In Settings, under Context, press **Change…** and choose that folder. On first run Undertone starts you off with its own folder in `Documents/Undertone/Context`, holding a page about you and one about the company to fill in, and two glossaries of common business, product and technology terms; copy anything useful from it into the shared folder.

**Undertone keeps its own section in that folder**, `Undertone/Meetings/`, and updates it after every meeting:

```text
Company context/                    the company's shared context
  products/ people/ projects/ ...   what the team already keeps (Undertone only reads these)
  glossary-products.md
  Undertone/                        Undertone's own section
    README.md                       says what the section is, for people and other tools
    Meetings/
      2026-12-16 10.15 Pipeline review.md
      2026-12-17 14.00 Partner call.md
```

Each meeting file is plain Markdown, easy for people and other tools to read:

```markdown
---
written-by: Undertone
meeting-id: 6f1c2a9e-…
meeting: Pipeline review
date: 2026-12-16 10.15
mode: Online meeting
---

# Pipeline review (Wednesday 16 December 2026, 10:15)

## Summary
- The launch is planned for spring.

## Actions
- [ ] **Alex**: send the deck

## Transcript

**Speaker 1** [0:00]
Morning all, shall we start with the pilot results?

**Alex** [0:03]
Yes, I've got the numbers here.
```

- **Notes, decisions and actions** are added after each meeting; the **transcript** too, unless you switch that off. Both switches are in Settings, under Context.
- If you rewrite a meeting's notes, its file is replaced, not duplicated. Undertone never changes any other file in the folder.
- In later meetings, Undertone searches this section for the parts that match the question, so an answer can draw on what was agreed last week.
- **Connect your other tools to the whole folder, this section included**: a Claude project or Claude Code setup, an MCP file server, a search index, or your company's knowledge base. They then see the same meeting record Undertone does.
- Transcripts hold what everyone said. If people who were not in a meeting can read the shared folder, turn transcripts off or keep the section somewhere narrower.

**What goes in the folder.** Markdown, text, PDF and Word files: notes on the company, its products, people, projects and documents. Press **Reload** (Settings, under Context) after changing them. Up to about 40,000 characters (Undertone's own model) or 480,000 (Claude) are sent whole with each question; bigger folders are searched for the parts that matter. Files with "glossary" in the name give instant explanations with no AI, one term per line:

```markdown
- **Churn (churn rate):** the share of customers, or of revenue, lost in a period because people stop paying.
```

## Choosing the AI

Settings, under AI, offers three choices. All three read the same company context.

| Choice | Good for | What to know |
|---|---|---|
| **Undertone's own model** (default) | Private meetings, no account, works offline | Qwen3 4B, an open model (Apache 2.0) run by [llama.cpp](https://github.com/ggml-org/llama.cpp) inside the app, on the graphics chip when it can. A **Large** option (Qwen3 30B-A3B, 18.6 GB) gives better answers on a machine with 32 GB or more. It reads the company context once, in the background, and saves that reading, so each meeting starts from it in seconds; it reads again only when the context changes. How fast it is depends on the graphics chip: on a 16 GB laptop with Intel Iris Xe graphics, the first reading of 7,600 tokens of company notes took about 6 minutes, and an answer takes about half a minute to a minute. Apple silicon and NVIDIA graphics are much faster. It closes after 15 minutes unused, to give its memory back. |
| **Claude** | The best and fastest answers | Paste an API key in the AI tab (kept in Windows Credential Manager or the macOS Keychain). Answers use Claude Opus 5.5 at low effort in fast mode, explanations Claude Haiku 5.5, notes Opus 5.5 at high effort. |
| **Your own model server** | A bigger model on another machine, such as an NVIDIA workstation | Anything that speaks the OpenAI chat format: Ollama (`http://localhost:11434/v1`), LM Studio, vLLM or llama.cpp's own server. Give its address and model name. |

Press **Test it** to check the choice works.

## Telling voices apart

With "Tell speakers apart by their voices" on (Settings, under Meetings), each finished phrase goes through a small voice model on the computer ([WeSpeaker ResNet34](https://huggingface.co/Wespeaker/wespeaker-voxceleb-resnet34-LM), 27 MB), which turns how the person sounds, their pitch, tone and timbre, into 256 numbers. Phrases whose numbers are close are grouped as one person. During the meeting each phrase is placed straight away; when the meeting ends every phrase is looked at again with the whole meeting in view, which fixes most early mistakes. Your own microphone stays "Me" (your name); the call's sound, or the room, is split into Speaker 1, Speaker 2 and so on. Voice prints are kept only in memory and are not saved.

**How accurate it is.** Measured on the test set of the [AMI meeting corpus](https://groups.inf.ed.ac.uk/ami/corpus/): six real meetings of four people each, about three hours, with the same settings the app uses.

| Audio | During the meeting | After the meeting |
|---|---|---|
| One microphone in the room | 91% of phrases to the right person (90% of talk time) | 93% of phrases (92% of talk time) |
| Each person on their own microphone, mixed (like a call) | 94% of phrases (91% of talk time) | 95% of phrases (92% of talk time) |

It found between three and six voices in these four-person meetings after the meeting, and sometimes more during it (up to eight). Its settings were tuned on these same meetings, so expect real meetings, with other rooms and microphones, to score a little lower.

**Compared with Wispr Flow.** Wispr Flow publishes no figures for telling speakers apart, so there is nothing to compare these numbers with. Measured against AMI, a standard public benchmark, Undertone gets about nine phrases in ten right.

**Where it goes wrong.** Two people with similar voices can be joined into one; one person can be split in two if their voice changes a lot (a cold, a much louder moment); phrases under 1.5 seconds never start a new voice; a phrase where two people talk over each other gets one label; and someone who says only a few words may be folded into another voice. It cannot know names: it says Speaker 1, not "Priya".

## Costs

With Undertone's own model or your own server, meetings cost nothing. With Claude, a one-hour meeting costs **about $0.50 to $1** (December 2026 prices): roughly $0.40 for ten answers, $0.20 for the notes and the rest for explanations and keeping the cache warm. Turning off fast mode roughly halves the answer cost. Speech and voice separation are always free.

## Privacy and consent

- Audio becomes text on your computer and is not sent anywhere. Audio files are kept only if you switch that on.
- With Undertone's own model, nothing leaves the computer. With Claude or your own server, meeting text and context files are sent there.
- The notes and transcripts Undertone adds to the context folder are read by whoever can read that folder (see above).
- **Tell people you are recording.** Undertone reminds you at the start of each meeting. Follow your organisation's policy and the law where the other people are.

## Troubleshooting

- **No "Them" text in online meetings.** Mac: allow Screen & System Audio Recording, then reopen the app. Windows: the call must play through your default speakers or headset.
- **Your own words appear twice, or the others appear as "Me".** You are on speakers: use headphones, or keep "Ignore my microphone when it picks up the call's sound" on (Settings, under Meetings).
- **Answers are slow with the built-in model.** On a laptop without a strong graphics chip, expect up to a minute per answer. Close other heavy apps, keep the company context short, or use Claude, or your own server on a faster machine. `local-model.log` shows whether it found the graphics chip and when it last read the context.
- **A shortcut does nothing.** Another app may use it. Settings, under Shortcuts, shows which could not be set; pick another.
- **Windows: transcription falls behind** (Undertone says so in the panel). Pick a smaller speech model in Settings, under Meetings.
- **Logs.** Windows: `%LOCALAPPDATA%\Undertone\undertone.log`, and `local-model.log` beside it for the built-in model. Mac: `~/Library/Logs/Undertone/local-model.log`.

## For developers

```text
mac/        Swift package: UndertoneCore (shared logic, tested on Linux too) and the Mac app
windows/    .NET 10: Undertone.Core (the same logic in C#), Undertone.Engine (AI, Whisper,
            voices, meetings, storage), Undertone (the WPF tray app) and the tests
shared/     parity/: expected outputs both versions are checked against; test-audio/
context/    the starter context pack bundled into both apps
docs/       PLAN.md: how it works and why
```

- **Windows:** `dotnet test windows/tests/Undertone.Tests` (runs on Linux too), `dotnet run --project windows/src/Undertone` (on Windows).
- **Mac:** `cd mac && swift test`, then `./scripts/build-app.sh` to build `dist/Undertone.app` (it downloads llama.cpp and sherpa-onnx, pinned by checksum, into `mac/.vendor`).
- **Shared behaviour:** the prompts, question spotting, glossary, context search, voice grouping, the meeting record and API requests exist in Swift and C#. `UNDERTONE_WRITE_PARITY=1 swift test` writes `shared/parity/`, and the C# tests fail if their output differs, so a change on one side has to be made on the other.
- **Tests that use real models** run when these are set, and are skipped otherwise: `UNDERTONE_LLAMA_SERVER` (a `llama-server` binary), `UNDERTONE_SHERPA_LIB` (the folder with sherpa-onnx's C library) and `UNDERTONE_MODEL_CACHE` (where test models are downloaded).
- **Self-tests:** both apps have `--self-test`, `--self-test-speech` and `--self-test-ai --model <file.gguf>`; Windows also has `--self-test-ui` for screenshots. GitHub Actions runs them on every pull request.
- Third-party parts and their licences: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
