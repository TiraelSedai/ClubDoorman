## Where to look

- [CODING_STANDARDS.md](CODING_STANDARDS.md): read before writing or reviewing C# code or tests.
- [README.md](README.md) (Russian): what the bot does in which chats, with thresholds, dataset review (Jev + Luna), admin commands and env vars.
  Read before changing or explaining a moderation decision or a dataset suggestion.
- [CONTEXT.md](CONTEXT.md) (Russian): glossary.
  Read when the user names a chat kind or a moderation action (платный / бесплатный чат, "dontdelete", "deletedontreport", "autoban"), and before naming a new concept.

The live dataset and approved users are SQLite tables; `data/spam-ham.txt` and `data/approved-users.txt` only seed empty ones, so editing them changes nothing in production.

## Commit messages

One short lowercase imperative line, e.g. `nag for delete rights instead of ignoring chats`: no `feat:` / `fix:` / `chore:` prefix, no AI attribution.
Add a body only when the reason is not obvious from the diff.
