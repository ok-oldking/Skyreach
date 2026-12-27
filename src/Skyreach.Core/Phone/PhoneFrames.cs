using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skyreach.Core.Phone;

/// <summary>Splits long messages, because a data channel need not take more than 64 KiB at once, and puts them together again.</summary>
internal sealed class PhoneFrames
{
    public const int LongestFrame = 60 * 1024, LongestMessage = 1024 * 1024;
    private const int PartSize = 42 * 1024;
    private readonly ArrayBufferWriter<byte> _data = new();
    private string? _id;
    private int _index, _count;

    /// <summary>Null when the message is too long.</summary>
    public static IReadOnlyList<string>? Split(string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        if (bytes.Length > LongestMessage) return null;
        if (bytes.Length <= LongestFrame) return [message];
        var id = Guid.NewGuid().ToString("N");
        var count = (bytes.Length + PartSize - 1) / PartSize;
        return Enumerable.Range(0, count).Select(i => new JsonObject
        {
            ["part"] = new JsonObject { ["id"] = id, ["index"] = i, ["count"] = count, ["data"] = Convert.ToBase64String(bytes.AsSpan(i * PartSize, Math.Min(PartSize, bytes.Length - i * PartSize))) }
        }.ToJsonString(PhoneJson.Options)).ToList(); // The default would write each + of the data as six characters.
    }

    /// <summary>The message that a frame completes, or null when more is to come. <see cref="InvalidDataException"/> for a wrong frame.</summary>
    public JsonObject? Add(string frame)
    {
        if (Encoding.UTF8.GetByteCount(frame) > LongestFrame) throw Fail("The frame is too long.");
        if (Parse(frame) is not { } json) throw Fail("The frame is no JSON object.");
        if (json["part"] is not JsonObject part) return _id == null ? json : throw Fail("A message is not complete.");
        if ((part.Text("id"), part.Number("index"), part.Number("count"), part.Text("data")) is not ({ } id, { } index, { } count, { } data)
            || count is < 1 or > LongestMessage / 1024 || index != _index || (_id == null ? index != 0 : id != _id || count != _count)) throw Fail("A part is missing.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data); }
        catch (FormatException) { throw Fail("The part is damaged."); }
        if (_data.WrittenCount + bytes.Length > LongestMessage) throw Fail("The message is too long.");
        _data.Write(bytes);
        (_id, _count, _index) = (id, (int)count, _index + 1);
        if (_index < _count) return null;
        var message = Parse(Encoding.UTF8.GetString(_data.WrittenSpan));
        Reset();
        return message ?? throw Fail("The message is no JSON object.");
    }

    private static JsonObject? Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private InvalidDataException Fail(string reason)
    {
        Reset();
        return new(reason);
    }

    private void Reset()
    {
        _data.Clear();
        (_id, _index, _count) = (null, 0, 0);
    }
}
