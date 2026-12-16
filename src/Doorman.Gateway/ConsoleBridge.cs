namespace Doorman.Gateway;

using System.Buffers;
using System.Text;
using System.Text.Json;
using Doorman.Core;

/// <summary>A message the Console page sent to the app, already validated by <see cref="ConsoleBridge.TryParse"/>.</summary>
/// <param name="Id">Correlation id chosen by the page, echoed in the reply; null when none.</param>
public abstract record ConsolePageMessage(string? Id);

/// <summary>The page loaded its script and is ready for messages. Payload: <c>{}</c>.</summary>
public sealed record ConsolePageReady(string? Id) : ConsolePageMessage(Id);

/// <summary>Round trip used by the test page: the app answers with the same text. Payload: <c>{"text": string}</c>.</summary>
public sealed record ConsolePageEcho(string? Id, string Text) : ConsolePageMessage(Id);

/// <summary>A message the app sends to the Console page. Serialized only by <see cref="ConsoleBridge.Serialize"/>.</summary>
/// <param name="Id">The id of the page message this answers; null for messages the app starts.</param>
public abstract record ConsoleHostMessage(string? Id);

/// <summary>
/// The connection picked in the app, or none. Only name, engine and environment: the page never receives an address,
/// a user, a password or a token. Payload: <c>{"connection": null | {"name", "kind", "environment"}}</c>.
/// </summary>
public sealed record ConsoleHostConnection(string? Id, ConsoleConnectionView? Connection) : ConsoleHostMessage(Id);

/// <summary>The app's theme, so the page follows it. Payload: <c>{"theme": "light" | "dark"}</c>.</summary>
public sealed record ConsoleHostTheme(string? Id, bool Dark) : ConsoleHostMessage(Id);

/// <summary>Answer to <see cref="ConsolePageEcho"/>. Payload: <c>{"text": string}</c>.</summary>
public sealed record ConsoleHostEcho(string? Id, string Text) : ConsoleHostMessage(Id);

/// <summary>The app refused a page message. Payload: <c>{"code": string}</c> (one of <see cref="ConsoleBridge"/>'s error codes).</summary>
public sealed record ConsoleHostError(string? Id, string Code) : ConsoleHostMessage(Id);

/// <summary>What the page may know about a connection.</summary>
public sealed record ConsoleConnectionView(string Name, DatabaseKind Kind, EnvironmentKind Environment)
{
    /// <summary>The view of a saved connection: name, engine and environment, nothing else.</summary>
    public static ConsoleConnectionView From(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return new ConsoleConnectionView(profile.Name, profile.Kind, profile.Environment);
    }
}

/// <summary>
/// The typed JSON bridge between the app and the Console page (WebView2 <c>postMessage</c>, strings both ways).
/// Every message is an envelope <c>{"v": 1, "type": string, "id"?: string, "payload": object}</c>. The app accepts from the
/// page only the types listed in <see cref="PageTypes"/>, each with an exact payload, and refuses anything else: not JSON,
/// too long, wrong version, unknown type or property, missing or mistyped field, bad id. The page (bridge.js) checks what it
/// receives the same way. Messages to the page are written field by field, so nothing beyond the records above can leak.
/// </summary>
public static class ConsoleBridge
{
    /// <summary>Protocol version carried in every envelope.</summary>
    public const int Version = 1;

    /// <summary>Longest message accepted from the page, in characters.</summary>
    public const int MaxMessageLength = 64 * 1024;

    /// <summary>Longest text of an echo.</summary>
    public const int MaxTextLength = 4000;

    /// <summary>Longest correlation id (letters, digits, '-' and '_').</summary>
    public const int MaxIdLength = 64;

    /// <summary>Error code: the message is not a valid envelope or payload.</summary>
    public const string InvalidMessage = "invalid-message";

    /// <summary>Error code: the type is not one the app accepts.</summary>
    public const string UnknownType = "unknown-type";

    /// <summary>Types the page may send.</summary>
    public static IReadOnlyList<string> PageTypes { get; } = ["ready", "echo"];

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 8 };

    /// <summary>
    /// Reads a message from the page. False, with <paramref name="error"/> set to <see cref="InvalidMessage"/> or
    /// <see cref="UnknownType"/>, when it is refused; <paramref name="id"/> is the envelope's id when it could be read, so
    /// the refusal can still be answered.
    /// </summary>
    public static bool TryParse(string? json, out ConsolePageMessage? message, out string? error, out string? id)
    {
        message = null;
        error = InvalidMessage;
        id = null;
        if (string.IsNullOrEmpty(json) || json.Length > MaxMessageLength)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, DocumentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !OnlyProperties(root, "v", "type", "id", "payload"))
            {
                return false;
            }

            if (root.TryGetProperty("id", out var idElement))
            {
                if (idElement.ValueKind != JsonValueKind.String || !IsValidId(idElement.GetString()))
                {
                    return false;
                }

                id = idElement.GetString();
            }

            if (!root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number)
                || number != Version)
            {
                return false;
            }

            if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            switch (typeElement.GetString())
            {
                case "ready":
                    if (!OnlyProperties(payload))
                    {
                        return false;
                    }

                    message = new ConsolePageReady(id);
                    break;

                case "echo":
                    if (!OnlyProperties(payload, "text")
                        || !payload.TryGetProperty("text", out var text)
                        || text.ValueKind != JsonValueKind.String
                        || text.GetString() is not { Length: <= MaxTextLength } value)
                    {
                        return false;
                    }

                    message = new ConsolePageEcho(id, value);
                    break;

                default:
                    error = UnknownType;
                    return false;
            }

            error = null;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The JSON text of a message to the page.</summary>
    public static string Serialize(ConsoleHostMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", Version);
            writer.WriteString("type", message switch
            {
                ConsoleHostConnection => "connection",
                ConsoleHostTheme => "theme",
                ConsoleHostEcho => "echo",
                ConsoleHostError => "error",
                _ => throw new ArgumentException("Unknown message type.", nameof(message)),
            });
            if (message.Id is { } id)
            {
                if (!IsValidId(id))
                {
                    throw new ArgumentException("Invalid message id.", nameof(message));
                }

                writer.WriteString("id", id);
            }

            writer.WriteStartObject("payload");
            switch (message)
            {
                case ConsoleHostConnection { Connection: null }:
                    writer.WriteNull("connection");
                    break;

                case ConsoleHostConnection { Connection: { } connection }:
                    writer.WriteStartObject("connection");
                    writer.WriteString("name", connection.Name);
                    writer.WriteString("kind", connection.Kind.ToString());
                    writer.WriteString("environment", connection.Environment.ToString());
                    writer.WriteEndObject();
                    break;

                case ConsoleHostTheme theme:
                    writer.WriteString("theme", theme.Dark ? "dark" : "light");
                    break;

                case ConsoleHostEcho echo:
                    writer.WriteString("text", echo.Text.Length <= MaxTextLength ? echo.Text : echo.Text[..MaxTextLength]);
                    break;

                case ConsoleHostError failure:
                    writer.WriteString("code", failure.Code);
                    break;
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>True when every property of <paramref name="element"/> is one of <paramref name="allowed"/>, each once.</summary>
    private static bool OnlyProperties(JsonElement element, params string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
            {
                return false;
            }
        }

        return true;
    }
}
