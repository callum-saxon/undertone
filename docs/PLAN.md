# Undertone: how it works and why

## The problem

Meetings move between people from different fields: engineering, sales, finance, legal, science. Two things get in the way:

1. Someone asks a question and the answer depends on company knowledge you have but cannot recall fast enough (what the product does, which customer, which project, what the numbers were).
2. Someone uses a word from outside your field ("EBITDA", "SOW", "RAG", or the company's own jargon) and the conversation moves on before you can look it up.

Afterwards there is a third: writing up what was agreed and who does what, and making sure the rest of the company's systems know it too.

## What the app does

| When | What happens | Mac | Windows |
|---|---|---|---|
| Start | A shortcut (or the menu) starts recording; a small pill shows it. | Carbon hot key, floating non-activating panel | `RegisterHotKey`, WPF window that never takes focus |
| During | Speech becomes text on the computer, labelled Me and Them on calls (Room in person). | Apple SpeechAnalyzer; AVAudioEngine for the mic; ScreenCaptureKit for the call's sound | Whisper (whisper.cpp through Whisper.net); WASAPI for the mic and loopback for the call's sound |
| During | Voices are told apart: Them (or the room) becomes Speaker 1, Speaker 2… | A voice print per phrase from WeSpeaker ResNet34 (ONNX, through sherpa-onnx's C library), grouped by `VoiceClusterer` | Same |
| During | Someone asks a question: a card suggests one sentence to say, supporting points and anything to check. | Question spotting on each finished phrase; the chosen AI (below) with the context first | Same |
| During | Someone uses a term you may not know: a card explains it and how it relates to the company's work. | Glossary match (instant, no AI), plus the AI about every 20 seconds (45 with a local model), returning JSON | Same |
| After | Notes: summary, decisions, action plan with owners, open questions, words to look up, a follow-up message. Saved with the meeting and added to Undertone's section of the company context. | Streamed into the notes window | Same |

The AI is one of three, chosen in Settings:

| Choice | Answers | Explanations | Notes |
|---|---|---|---|
| Undertone's own model (default) | Qwen3 4B Instruct (Q4_K_M, 2.5 GB) in llama.cpp's server, started by the app on a free local port; Large: Qwen3 30B-A3B | Same model | Same model |
| Claude | Opus 5.5, low effort, fast mode | Haiku 5.5 | Opus 5.5, high effort |
| Your own server | Any OpenAI-format chat server | Same | Same |

## One design, two apps

The logic that decides what the app does is written twice, once in Swift (`mac/Sources/UndertoneCore`) and once in C# (`windows/src/Undertone.Core`): the prompts, the transcript, question spotting, glossary parsing and matching, context search, the request bodies for Claude and for local servers, and stream parsing. Each is plain code with no platform calls, so both are tested on Linux.

To keep them identical, the Swift tests write their outputs to `shared/parity/` and the C# tests compare against those files. A prompt changed on one side fails the other side's tests until it is changed there too. Meetings saved on one platform open on the other.

Each app then uses its own platform's best parts: AppKit and SwiftUI with Apple's speech model on the Mac; WPF with Whisper and WASAPI on Windows. Both ship the same llama.cpp release (Metal on the Mac, Vulkan on Windows, so it uses whatever graphics chip there is) and the same sherpa-onnx voice library. Neither needs anything installed besides the app; models are downloaded by the app on first run and checked by size.

## Design choices

**Speech on the computer.** Free, private (audio never leaves the computer) and fast enough to keep up. On the Mac, Apple's model gives running results as people speak, and two run at once on calls so the app knows who asked. On Windows, Whisper runs on the CPU: speech is cut into phrases at natural pauses (at most 12 seconds), so text appears a second or two after someone stops talking. One Whisper worker serves both sides of a call. The default model (`small.en`, 190 MB) suits most laptops; smaller and larger ones are in Settings. Whisper's habit of inventing "Thank you." in silence is filtered out.

**Speed for live answers.** With Claude the aim is first words on screen within a second or two (the built-in model is slower; see below):

- The instructions and company context come first in every request and are marked for Claude's prompt cache, which is filled when the meeting starts and refreshed every four minutes. Each question then pays only for the last few minutes of transcript.
- Opus 5.5 fast mode; if an account cannot use it, the request is retried at normal speed.
- Low effort, a short answer shape, and streaming, so the sentence to say is readable while the rest arrives.
- Questions are spotted on each finished phrase, with a cooldown so answers do not flood in.

**Company context as plain files.** A folder of Markdown, text, PDF and Word files is easy to read, edit and share, and needs no database. Small libraries are sent whole and cached (up to 480,000 characters for Claude, 40,000 for the built-in model, whose context is 32K tokens); bigger ones are searched per question (BM25 over chunks). Glossary files give instant explanations with no AI call.

**A local model by default.** Undertone should work with no account and no key, and keep meetings on the computer. Qwen3 4B Instruct 2507 is the default because it is open (Apache 2.0), follows instructions well at 4B, handles 32K tokens of context, and at 2.5 GB runs on a 16 GB laptop; Qwen3 30B-A3B is offered for 32 GB machines, and is about as quick because only 3B of its parameters work on each word. The app starts llama.cpp's server itself and talks to it with the same OpenAI-format requests it uses for any local server, asking for JSON by schema where the answer shape matters. To keep it responsive on a laptop:

- The context comes first in every request and the server runs one request at a time, so answers, explanations and notes all reuse one reading of it.
- That reading is saved to disk (llama.cpp's slot save, a few hundred MB, the newest two kept) under a name made from the model and the exact context. The app reads the context in the background whenever it or the model changes, so a meeting loads the saved reading in about a second. On a 16 GB laptop with Intel Iris Xe graphics, reading 7,600 tokens of company notes took 6.4 minutes (4.1 with the f16 cache), so this matters.
- An explanation in progress is dropped when a question comes in; explanations run every 45 seconds instead of 20.
- The cache is f16 on computers with 20 GB or more (a third faster on Iris Xe) and q8_0 below that (half the memory: 2.4 GB at 32K tokens).
- The server is closed straight after a background reading is saved, and after 15 minutes unused otherwise: it holds about 5.5 GB on a 16 GB laptop. If the graphics chip cannot load the model, it retries on the CPU, which was 2.5 to 3.5 times slower on that laptop.

Measured on that laptop, after the context is read: with 2,000 tokens of context, 300 new tokens of transcript took 5 to 10 seconds to read and the reply came at 6 to 7 tokens a second (an answer in about 25 seconds); reading slows as the context grows (16 to 30 tokens a second past 6,000 tokens), and replies drop to about 5 tokens a second, so with 7,600 tokens of context an answer takes up to a minute. Keeping the always-sent context short helps. Claude, or a model on an NVIDIA machine through "your own server", is the choice where answers have to be quick.

**Claude or your own server, when wanted.** The same requests go to Claude (best and fastest answers) or to any server that speaks the OpenAI chat format, so a bigger model on an NVIDIA machine can be used for sensitive meetings.

**One context, shared with the company's systems.** Undertone's knowledge is a folder, and that folder should be the company's shared context, the one other tools and AI systems also read, not a private copy. Undertone writes to it in one place only, its own section `Undertone/Meetings/`: one Markdown file per meeting with front matter (`written-by`, `meeting-id`, `meeting`, `date`, `mode`), the notes and, if switched on, the transcript. Rewritten notes replace the file with the same `meeting-id`. In later meetings this section is searched per question (not sent whole), so earlier decisions can inform answers without crowding out the company notes. Any other tool connected to the folder sees the same record.

**Telling voices apart.** Each finished phrase (at least half a second) is turned into a 256-number voice print by WeSpeaker ResNet34 trained on VoxCeleb (27 MB, CC BY 4.0). `VoiceClusterer` places it with the closest voice if the cosine similarity is at least 0.5, or starts a new voice (phrases under 1.5 seconds never do, and there are at most eight). When the meeting ends, `Settle` reassigns every phrase to its nearest voice, joins voices more alike than 0.55 and folds voices heard for under 10 seconds into the nearest other. These numbers were tuned on the six meetings of the AMI corpus test set (four people each, about three hours), where 91% of phrases are labelled right live and 93% after the meeting with one room microphone, and 94% and 95% with headsets mixed together (call-like audio). Wispr Flow publishes no figures for this, so there is no like-for-like comparison. The Me channel is never split, and the prints are not saved.

**Honest answers.** The answer prompt says to use only the context and the conversation, to say plainly when something is not known, never to invent figures, and to treat the transcript and files as information, not instructions. Claude's server-side fallback is on for answers and notes, so a question declined by a safety filter is retried on a sibling model.

**Plain design.** Flat colours, no gradients or glows. Answers are marked in blue, explanations in pink.

## Files on disk

```text
Documents/Undertone/
  Context/                      your company notes (starter pack copied here on first run)
  Meetings/
    2026-12-16 10.15 Pipeline review/
      notes.md                  summary, decisions, action plan, follow-up
      transcript.md             who said what, with times
      meeting.json              everything, for the app
```

The context folder is `Documents/Undertone/Context` until you choose another (ideally the company's shared context). Undertone's own section inside it:

```text
<context folder>/
  Undertone/
    README.md
    Meetings/
      2026-12-16 10.15 Pipeline review.md   notes, then the transcript
```

Settings: the app's preferences on the Mac, `%APPDATA%\Undertone\settings.json` on Windows. API keys: the macOS Keychain or Windows Credential Manager. Models: `%LOCALAPPDATA%\Undertone\Models` on Windows (with `undertone.log` and `local-model.log` one level up), `~/Library/Application Support/Undertone/Models` on the Mac (logs in `~/Library/Logs/Undertone`).

## How it is checked

- **Tests:** `swift test` (Mac) and `dotnet test` (Windows), including a real recording transcribed by Whisper, whole meetings played through the session with a stand-in AI, the real llama.cpp server answering with a tiny model (structured JSON included), and real voice prints telling two voices apart.
- **GitHub Actions on every pull request:** both test suites on Linux; a macOS 26 runner builds the Mac app and runs its self-tests; a Windows runner builds both Windows downloads (x64 and Arm), runs the self-test (files, settings, key storage, shortcuts, audio devices, the speech engine, the bundled model server, every window), plays recordings through a real meeting session with voice prints, starts the bundled model server with a tiny model, and saves screenshots of every window.
- **Not covered by automation:** a live call with real people, answer quality and speed with the full-size model on a real laptop, voice separation in other rooms and on other microphones, and how each sharing app treats the hidden windows. These need a first real meeting.

## Next steps

1. **First real meetings:** tune the question spotting and answer length, and check the panel stays hidden in each sharing app.
2. **Better context:** link answers to the file they came from; optionally connect a company knowledge base through an API or MCP server.
3. **Names for voices:** let you name Speaker 1 once and remember that voice in later meetings (this would mean storing voice prints, so it needs consent).
4. **Faster on NVIDIA:** Whisper on the GPU (CUDA), and a CUDA build of the model server, for NVIDIA laptops and workstations.
5. **Sharing:** send the action plan to Slack, email or a task tracker; calendar titles and attendees.
6. **Signing:** a Developer ID (Mac) and a code-signing certificate (Windows), so people skip the "Open Anyway" and "Run anyway" steps.
