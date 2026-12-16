# Context folder

Everything in this folder (Markdown, text, PDF and Word files, in any sub-folder) is given to the app as background when it answers questions and explains words during a meeting. README files like this one are skipped.

This starter pack is deliberately general. It holds no company's information:

- `about-me.md`: who you are and how you like answers. Fill it in.
- `company.md`: headings for notes about your company. Fill them in, or better, use your company's own shared notes (below).
- `glossary-*.md`: plain-English explanations of common business, product and technology terms. When someone says one, its card appears at once, before any AI call. Add your own terms with lines like `- **Term (ABBR):** explanation`.

Both apps copy this starter folder to `Documents/Undertone/Context` the first time they run. Edit the copy there, not this one; the app reads the copy. Better still, point the app at your company's shared context folder (Settings, under Context) and copy what is useful from here into it.

The app adds its own section to whichever folder it uses: `Undertone/Meetings/`, one file per meeting with its notes and transcript. Other tools that read the same folder see it too.

How much is sent whole with each question: up to about 40,000 characters with Undertone's own model, and about 480,000 with Claude, which caches it so every question in a meeting reuses it quickly and cheaply. Larger folders still work: the app then picks the most relevant pieces for each question. With Undertone's own model, a shorter context also means faster answers.
