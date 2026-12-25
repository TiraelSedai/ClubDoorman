# Coding standards

## Formatting

CI rejects code that csharpier would reformat.
The pre-commit hook that formats staged files is local and untracked, so without it run `dotnet tool restore && dotnet csharpier format .` before committing.

## Tests

Test moderation end to end: `Fixture.Create(...)` in `ClubDoorman.Test/MessageProcessorMlOverrideTests.cs` fakes Telegram, Luna and Jev over HTTP with in-memory SQLite, and drives `HandleUpdate` or `CheckMessageContent`.
Add such tests to that file, extending the parameters of `Create` when a scenario needs a new knob.
