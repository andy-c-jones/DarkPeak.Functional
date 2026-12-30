# darkpeak-functional

An opt-in agent skill that makes coding agents write strictly functional C# on .NET 11 with the [DarkPeak.Functional](https://github.com/andy-c-jones/DarkPeak.Functional) libraries.

> **Warning: the skill triggers on all C# writing.** Install it only if you want all the C# your agents write to be in this extremely functional style. It may add `DarkPeak.Functional` package references to your projects. See the [repository README](https://github.com/andy-c-jones/DarkPeak.Functional#agent-skill-for-strictly-functional-c-opt-in) for install, disable and uninstall commands.

## What the skill does

- Writes immutable records with `init` and `required` members, `with` expressions, closed hierarchies and C# 15 unions, and LINQ and pattern matching instead of loops and mutation.
- Models absence with `Option`, expected failure with `Result`, and accumulated errors with `Validation`, instead of `null` and exceptions.
- Uses the library for retries, circuit breaking, bulkheads, timeouts, memoization, HTTP, ASP.NET results, Dapper, EF Core, Mediator, health checks, JSON and message queues (consumers, publishing, request/reply, outbox) instead of hand-rolling them.
- Keeps framework-mandated mutable types at the edges and maps them to immutable domain types.

## Layout

| Path | Purpose |
|------|---------|
| `skills/darkpeak-functional/SKILL.md` | Compact router that loads on every C# task |
| `skills/darkpeak-functional/references/` | One file per package or topic, loaded on demand |
| `skills/darkpeak-functional/examples/` | Compiled code that the references quote |

The examples compile, and API coverage is checked, by `tests/DarkPeak.Functional.Skill.Tests` in the repository. See "Maintaining the agent skill" in `.github/copilot-instructions.md` for how to keep it in step with the libraries.
