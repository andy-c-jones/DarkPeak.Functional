namespace DarkPeak.Functional.Tests;

public class FailableShould
{
    private static TResponse Fail<TResponse>(Error error) where TResponse : IFailable<TResponse, Error> =>
        TResponse.Fail(error);

    private static Error? ErrorOf<TResponse>(TResponse response) where TResponse : IFailable<TResponse, Error> =>
        response.TryGetError(out var error) ? error : null;

    [Test]
    public async Task Create_a_failed_result_from_an_error()
    {
        var error = new NotFoundError { Message = "missing" };

        var result = Fail<Result<int, Error>>(error);

        await Assert.That(result).IsTypeOf<Failure<int, Error>>();
        await Assert.That(((Failure<int, Error>)result).Error).IsSameReferenceAs(error);
    }

    [Test]
    public async Task Report_the_error_of_a_failure()
    {
        var error = new ConflictError { Message = "taken" };
        Result<string, Error> result = Result.Failure<string, Error>(error);

        await Assert.That(ErrorOf(result)).IsSameReferenceAs(error);
    }

    [Test]
    public async Task Report_no_error_for_a_success()
    {
        Result<string, Error> result = Result.Success<string, Error>("ok");

        await Assert.That(ErrorOf(result)).IsNull();
    }
}
