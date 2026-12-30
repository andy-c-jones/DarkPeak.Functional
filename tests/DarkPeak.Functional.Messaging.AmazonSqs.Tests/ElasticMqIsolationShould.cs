using Amazon.Runtime;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

// The contract suite against ElasticMQ creates and deletes queues on an endpoint that may be shared, so it must touch only what it created and
// must never run against Amazon SQS. These cases run without Docker.
public sealed class ElasticMqIsolationShould
{
    [Test]
    [Arguments("https://sqs.eu-west-1.amazonaws.com")]
    [Arguments("https://sqs.us-gov-west-1.amazonaws.com/123456789012")]
    [Arguments("https://sqs.cn-north-1.amazonaws.com.cn")]
    [Arguments("not a url")]
    [Arguments("ftp://localhost:9324")]
    public async Task Refuse_an_endpoint_that_is_Amazon_SQS_or_not_a_URL(string url)
    {
        Action check = () => ElasticMqFixture.EnsureNotAws(url);

        await Assert.That(check).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments("http://localhost:9324")]
    [Arguments("http://127.0.0.1:4566")]
    [Arguments("http://elasticmq:9324")]
    public async Task Accept_a_local_endpoint(string url)
    {
        Action check = () => ElasticMqFixture.EnsureNotAws(url);

        await Assert.That(check).ThrowsNothing();
    }

    [Test]
    public async Task Delete_the_queue_by_its_exact_name_and_leave_every_other_queue_alone()
    {
        await using var rig = Rig.Create();
        var mine = rig.Queue();
        var neighbour = rig.Queue();
        var reply = $"{rig.Options.ReplyQueuePrefix}neighbour";
        rig.Broker.CreateQueue(reply);

        await QueueCleanup.DeleteAsync(rig.Broker.Client, mine);

        await Assert.That(rig.Broker.Exists(mine)).IsFalse();
        await Assert.That(rig.Broker.Exists(neighbour)).IsTrue();
        await Assert.That(rig.Broker.Exists(reply)).IsTrue();
    }

    [Test]
    public async Task Ignore_a_queue_that_is_already_gone()
    {
        await using var rig = Rig.Create();

        Func<Task> cleanup = () => QueueCleanup.DeleteAsync(rig.Broker.Client, "never-existed");

        await Assert.That(cleanup).ThrowsNothing();
    }

    [Test]
    public async Task Not_hide_a_failure_that_is_not_a_missing_queue()
    {
        await using var rig = Rig.Create();
        var queue = rig.Queue();
        rig.Broker.Fail("GetQueueUrl", () => Rig.ServiceError("AccessDenied", System.Net.HttpStatusCode.Forbidden), times: 1);

        Func<Task> cleanup = () => QueueCleanup.DeleteAsync(rig.Broker.Client, queue);

        await Assert.That(cleanup).Throws<AmazonServiceException>();
        await Assert.That(rig.Broker.Exists(queue)).IsTrue();
    }
}
