using Azure.Messaging.ServiceBus;
using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

// Request/reply over a session-enabled reply queue: one session per channel, kept for as long as the channel is open.
public sealed class ServiceBusRequestReplyShould
{
    [Test]
    public async Task Refuse_to_open_a_reply_channel_when_no_reply_queue_is_configured()
    {
        await using var rig = Rig.Create();

        var opened = await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);

        var error = ((Failure<IReplyChannel, Error>)opened).Error;
        await Assert.That(error).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(error.Code).IsEqualTo("REPLY_QUEUE_NOT_CONFIGURED");
    }

    [Test]
    public async Task Open_every_channel_on_a_session_of_its_own_on_the_reply_queue()
    {
        await using var rig = WithReplyQueue();
        rig.AddQueue("replies", sessions: true);

        await using var one = await OpenAsync(rig, new Recorder());
        await using var two = await OpenAsync(rig, new Recorder());

        await Assert.That(one.Address.Destination).IsEqualTo("replies");
        await Assert.That(one.Address.Session).StartsWith("dpf-reply-");
        await Assert.That(two.Address.Destination).IsEqualTo("replies");
        await Assert.That(two.Address.Session).IsNotEqualTo(one.Address.Session);
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "accept-session replies")).IsEqualTo(2);
        await Assert.That(rig.Log.With(421).Length).IsEqualTo(2);
    }

    [Test]
    public async Task Deliver_a_reply_to_its_channel_and_complete_it()
    {
        await using var rig = WithReplyQueue();
        var queue = rig.AddQueue("replies", sessions: true);
        var replies = new Recorder();
        await using var channel = await OpenAsync(rig, replies);

        await rig.SendAsync("replies", "reply-1", key: channel.Address.Session);
        var reply = await replies.NextAsync();

        await Assert.That(reply.MessageId).IsEqualTo("reply-1");
        await Eventually.HoldsAsync(() => queue.LiveCount == 0, "the reply is completed");
        await Assert.That(rig.Bus.Entries()).Contains("complete replies reply-1");
    }

    [Test]
    public async Task Keep_its_session_and_renew_the_lock_however_long_it_waits_for_a_reply()
    {
        await using var rig = WithReplyQueue(fakeClock: true);
        rig.AddQueue("replies", sessions: true);
        var replies = new Recorder();
        await using var channel = await OpenAsync(rig, replies);

        // An ordered consumer gives an idle session up after SessionIdleTimeout (5 seconds); a reply channel keeps the one it was opened on.
        await Eventually.AdvanceUntilAsync(
            rig.Clock,
            TimeSpan.FromSeconds(5),
            () => rig.Bus.Entries().Count(entry => entry == "renew-session replies") >= 3,
            "the session lock is renewed while the channel waits");

        await Assert.That(rig.Bus.Entries()).DoesNotContain("release-session replies");
        await Assert.That(rig.Log.With(409)).IsEmpty();

        await rig.SendAsync("replies", "reply-1", key: channel.Address.Session);
        var reply = await replies.NextAsync();
        await Assert.That(reply.MessageId).IsEqualTo("reply-1");
    }

    [Test]
    public async Task Take_its_session_again_when_the_session_lock_is_lost()
    {
        await using var rig = WithReplyQueue();
        var queue = rig.AddQueue("replies", sessions: true);
        var replies = new Recorder();
        await using var channel = await OpenAsync(rig, replies);
        var session = channel.Address.Session!;

        queue.RevokeSession(session);
        await Eventually.HoldsAsync(
            () => rig.Bus.Entries().Count(entry => entry == "accept-session replies") == 2,
            "the channel takes its own session again");

        await rig.SendAsync("replies", "reply-1", key: session);
        var reply = await replies.NextAsync();

        await Assert.That(reply.MessageId).IsEqualTo("reply-1");
        await Assert.That(rig.Log.With(410).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Release_the_session_when_the_channel_is_disposed_and_leave_a_late_reply_on_the_queue()
    {
        await using var rig = WithReplyQueue();
        var queue = rig.AddQueue("replies", sessions: true);
        var replies = new Recorder();
        var channel = await OpenAsync(rig, replies);
        var session = channel.Address.Session!;

        await channel.DisposeAsync();
        await channel.DisposeAsync();

        await Assert.That(rig.Bus.Entries().Count(entry => entry == "release-session replies")).IsEqualTo(1);
        await Assert.That(rig.Log.With(422).Length).IsEqualTo(1);

        await rig.SendAsync("replies", "late", key: session);
        await Assert.That(await replies.ArrivesAsync(TimeSpan.FromMilliseconds(400))).IsFalse();
        await Assert.That(queue.Live().Select(message => message.Id).ToArray()).IsEquivalentTo(["late"]);
    }

    [Test]
    public async Task Close_the_channels_that_are_open_when_the_transport_is_disposed()
    {
        var rig = WithReplyQueue();
        rig.AddQueue("replies", sessions: true);
        await OpenAsync(rig, new Recorder());

        await rig.DisposeAsync();

        await Assert.That(rig.Bus.Entries().Count(entry => entry == "release-session replies")).IsEqualTo(1);
    }

    [Test]
    public async Task Release_the_session_and_refuse_a_channel_that_was_still_opening_when_the_transport_was_disposed()
    {
        await using var rig = WithReplyQueue();
        rig.AddQueue("replies", sessions: true);
        var hold = rig.HoldFirst("accept-session");
        var opening = Task.Run(() => rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None));

        try
        {
            await Eventually.HoldsAsync(() => hold.Reached, "the channel is accepting its session");
            await rig.DisposeAsync();
        }
        finally
        {
            hold.Release();
        }

        var thrown = await Capture.ThrownAsync(() => opening);

        await Assert.That(thrown is ObjectDisposedException).IsTrue();
        await Assert.That(rig.Bus.Entries()).Contains("release-session replies");
        await Assert.That(rig.Log.With(421)).IsEmpty();
    }

    [Test]
    public async Task Keep_a_reply_session_when_a_reply_cannot_be_completed()
    {
        await using var rig = WithReplyQueue();
        rig.AddQueue("replies", sessions: true);
        var completes = 0;
        rig.Bus.Fault = (operation, _) =>
        {
            if (operation == "complete" && Interlocked.Increment(ref completes) == 1)
                throw new ServiceBusException("the connection dropped", ServiceBusFailureReason.ServiceCommunicationProblem);
        };

        var replies = new Recorder();
        await using var channel = await OpenAsync(rig, replies);

        await rig.SendAsync("replies", "reply-1", key: channel.Address.Session);
        await replies.NextAsync();
        await Eventually.HoldsAsync(() => rig.Log.With(416).Length == 1, "the failed completion is logged");
        await rig.SendAsync("replies", "reply-2", key: channel.Address.Session);
        var second = await replies.NextAsync();

        // Replies are independent of each other, so an unconfirmed settlement is no reason to release the channel's session.
        await Assert.That(second.MessageId).IsEqualTo("reply-2");
        await Assert.That(rig.Log.With(431)).IsEmpty();
        await Assert.That(rig.Bus.Entries().Count(entry => entry == "accept-session replies")).IsEqualTo(1);
    }

    [Test]
    public async Task Say_so_when_the_reply_queue_is_missing_or_has_no_sessions()
    {
        await using var rig = WithReplyQueue();

        var missing = await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);
        rig.AddQueue("replies");
        var plain = await rig.Transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);

        var missingError = ((Failure<IReplyChannel, Error>)missing).Error;
        var plainError = ((Failure<IReplyChannel, Error>)plain).Error;
        await Assert.That(missingError).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(missingError.Code).IsEqualTo("ENTITY_NOT_FOUND");
        await Assert.That(plainError).IsTypeOf<MessagingConfigurationError>();
        await Assert.That(plainError.Code).IsEqualTo("BROKER_REJECTED");
    }

    private static Rig WithReplyQueue(bool fakeClock = false) =>
        Rig.Create(fakeClock, options => options with { ReplyQueue = "replies" });

    private static async Task<IReplyChannel> OpenAsync(Rig rig, Recorder replies)
    {
        var opened = await rig.Transport.OpenReplyChannelAsync(replies.Processor, CancellationToken.None);
        return ((Success<IReplyChannel, Error>)opened).Value;
    }
}
