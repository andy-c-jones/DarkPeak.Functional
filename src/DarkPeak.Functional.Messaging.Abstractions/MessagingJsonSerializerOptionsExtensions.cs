using System.Text.Json;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Messaging;

/// <summary>Registers the messaging error types for <c>System.Text.Json</c>.</summary>
public static class MessagingJsonSerializerOptionsExtensions
{
    /// <summary>
    /// Registers <see cref="MessagingError"/> (<c>messaging</c>), <see cref="DeserializationError"/> (<c>deserialization</c>),
    /// <see cref="PublishError"/> (<c>publish</c>), <see cref="UnknownMessageTypeError"/> (<c>unknownMessageType</c>),
    /// <see cref="MessagingConfigurationError"/> (<c>messagingConfiguration</c>), <see cref="TransientError"/> (<c>transient</c>)
    /// and <see cref="PermanentError"/> (<c>permanent</c>). The discriminators are part of the wire contract and never change.
    /// </summary>
    /// <param name="options">The options to register the types on.</param>
    /// <returns>The same options, for chaining.</returns>
    public static JsonSerializerOptions AddMessagingErrorTypes(this JsonSerializerOptions options) => options
        .AddErrorType<MessagingError>("messaging")
        .AddErrorType<DeserializationError>("deserialization")
        .AddErrorType<PublishError>("publish")
        .AddErrorType<UnknownMessageTypeError>("unknownMessageType")
        .AddErrorType<MessagingConfigurationError>("messagingConfiguration")
        .AddErrorType<TransientError>("transient")
        .AddErrorType<PermanentError>("permanent");
}
