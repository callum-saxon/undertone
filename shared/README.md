# Shared test files

- `parity/`: what the shared logic (prompts, question spotting, glossary, context search, API requests and replies, saved meetings) should produce. The Mac tests write these files when run with `UNDERTONE_WRITE_PARITY=1 swift test`; the Windows tests fail if the C# version produces anything different. After changing that logic in Swift, regenerate them and make the same change in C#.
- `test-audio/jfk.wav`: 11 seconds of President Kennedy's 1961 inaugural address (public domain, 16 kHz mono), the sample whisper.cpp uses. The Windows tests transcribe it with a real Whisper model.
