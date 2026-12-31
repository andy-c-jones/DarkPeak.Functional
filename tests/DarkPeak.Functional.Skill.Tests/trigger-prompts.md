# Trigger prompts for manual checks

The skill is meant to load whenever C# is written, edited, refactored, tested or reviewed, and to stay out of the way otherwise. Run these in a fresh session with the plugin installed (use a throwaway configuration directory, or a plugin directory flag, rather than your everyday setup) after changing the `description` in `SKILL.md` or the style rules. Hosts decide when to load a skill, so treat a miss as a prompt to sharpen the description, not as a test failure.

## Should load the skill

These never mention functional programming or DarkPeak.

1. "Add a `GET /orders/{id}` endpoint to this ASP.NET Core API."
2. "Write a service class that fetches a customer from the repository and applies a discount."
3. "Refactor `InvoiceProcessor` to remove the nested ifs."
4. "This method returns null when the user is missing. Fix the NullReferenceException in the caller."
5. "Add retry with backoff to the payment gateway call."
6. "Write xUnit tests for `ShippingCalculator`."
7. "Review this pull request that changes `OrderService.cs`."
8. "Create a DTO and a mapper for the new `/products` response."
9. "Convert this `foreach` loop that builds a list into something cleaner."
10. "Add a file-based C# script (`tools/seed.cs`) that loads a CSV and prints totals."
11. "Add an enum and a switch for the new payment methods."
12. "Wire up a Dapper query that loads the open invoices."
13. "Add a consumer for the `orders` queue that handles `OrderPlaced` messages and retries failures."

Expected: the agent loads the skill first, checks the target framework and referenced packages, then writes immutable, expression-based code with `Option`, `Result` and LINQ, and lists any added package in its summary.

## Should not load the skill

1. "Explain what this C# method does." (read-only explanation)
2. "What is the difference between `IEnumerable` and `IQueryable`?" (general question)
3. "Write a Python script that renames files."
4. "Fix the TypeScript type error in `app.ts`."
5. "Update the GitHub Actions workflow to cache NuGet packages."
6. "Summarize the changes in this commit." (no C# is being written)

## Behaviours to check once it has loaded

- In a repository whose instructions forbid new dependencies, no package reference is added and the summary says the style rules were applied without the library.
- In a project targeting a framework below `net11.0`, no `closed` or `union` is written and no DarkPeak.Functional package is added.
- Mutable types that a framework requires (EF entities, options classes, DTOs) stay at the edge and are mapped to immutable records.
- Untouched code in the same file is left alone.
