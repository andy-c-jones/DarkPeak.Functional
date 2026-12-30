using System.Diagnostics.CodeAnalysis;
using Mediator;

namespace DarkPeak.Functional.Mediator.Tests;

// Messages and handlers for the tests that run the behaviors through the real Mediator source generator
// and a real service provider. The Mediator source generator discovers the handlers in this assembly.

public sealed record Greet(string Name) : IResultCommand<string>, IValidate
{
    public bool IsValid([NotNullWhen(false)] out ValidationError? error)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            error = new ValidationError { Message = "Name is required" };
            return false;
        }

        error = null;
        return true;
    }
}

public sealed class GreetHandler : ICommandHandler<Greet, Result<string, Error>>
{
    public ValueTask<Result<string, Error>> Handle(Greet command, CancellationToken cancellationToken) =>
        new(Result.Success<string, Error>($"Hello {command.Name}"));
}

public sealed record Explode : IResultCommand<string>;

public sealed class ExplodeHandler : ICommandHandler<Explode, Result<string, Error>>
{
    public ValueTask<Result<string, Error>> Handle(Explode command, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("kaboom");
}

// Throws OperationCanceledException whether or not the caller's token is cancelled, like a handler whose own
// timeout fires or that observes the caller's cancellation.
public sealed record Abandon : IResultCommand<string>;

public sealed class AbandonHandler : ICommandHandler<Abandon, Result<string, Error>>
{
    public ValueTask<Result<string, Error>> Handle(Abandon command, CancellationToken cancellationToken) =>
        throw new OperationCanceledException("abandoned", cancellationToken);
}

public sealed record BrokenValidator : IResultCommand<string>, IValidate
{
    public bool IsValid([NotNullWhen(false)] out ValidationError? error) =>
        throw new InvalidOperationException("validator blew up");
}

public sealed class BrokenValidatorHandler : ICommandHandler<BrokenValidator, Result<string, Error>>
{
    public ValueTask<Result<string, Error>> Handle(BrokenValidator command, CancellationToken cancellationToken) =>
        new(Result.Success<string, Error>("unreachable"));
}

public sealed record FindOrder(int Id) : IResultQuery<int>;

public sealed class FindOrderHandler : IQueryHandler<FindOrder, Result<int, Error>>
{
    public ValueTask<Result<int, Error>> Handle(FindOrder query, CancellationToken cancellationToken) =>
        new(Result.Failure<int, Error>(new NotFoundError { Message = $"Order {query.Id} not found" }));
}

public sealed record Archive : IResultCommand;

public sealed class ArchiveHandler : ICommandHandler<Archive, Result<Unit, Error>>
{
    public ValueTask<Result<Unit, Error>> Handle(Archive command, CancellationToken cancellationToken) =>
        new(Result.Success<Unit, Error>(Unit.Value));
}

public sealed record Echo(string Text) : ICommand<string>;

public sealed class EchoHandler : ICommandHandler<Echo, string>
{
    public ValueTask<string> Handle(Echo command, CancellationToken cancellationToken) =>
        new($"echo {command.Text}");
}
