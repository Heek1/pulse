using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;
using Pulse.Core.Query;

namespace Pulse.UnitTests.Core;

public sealed class ActivityCursorTests
{
    private static readonly DateTimeOffset Ended = new DateTimeOffset(2026, 12, 21, 11, 59, 50, TimeSpan.Zero).AddTicks(1_234_560);

    [Theory]
    [InlineData("s")]
    [InlineData("chat-42/день 🌧")]
    public void Cursor_RoundTrips(string text)
    {
        var cursor = new ActivityCursor(Ended, text);

        ActivityCursor.TryDecode(cursor.Encode(), out var decoded).ShouldBeTrue();
        decoded.ShouldBe(cursor);
    }

    [Fact]
    public void Cursor_TakesTheLongestRefThatCanBeStored()
    {
        var cursor = new ActivityCursor(Ended, new string('漢', 256));

        ActivityCursor.TryDecode(cursor.Encode(), out var decoded).ShouldBeTrue();
        decoded.ShouldBe(cursor);
    }

    public static TheoryData<string?> Forged => new()
    {
        (string?)null,
        string.Empty,
        "not a cursor",
        Encode(1, []), // no ref
        Encode(-1, "s"u8), // before 1970
        Encode(long.MaxValue, "s"u8), // after year 9999
        Encode(1, [0xff]), // not UTF-8
        Encode(1, "a\0b"u8), // PostgreSQL text cannot hold it
        Encode(1, Encoding.UTF8.GetBytes(new string('a', 257))),
        new string('A', 5_000),
    };

    [Theory]
    [MemberData(nameof(Forged))]
    public void Cursor_RejectsAnythingElse(string? value) => ActivityCursor.TryDecode(value, out _).ShouldBeFalse();

    private static string Encode(long microseconds, ReadOnlySpan<byte> text)
    {
        var bytes = new byte[8 + text.Length];
        BinaryPrimitives.WriteInt64BigEndian(bytes, microseconds);
        text.CopyTo(bytes.AsSpan(8));
        return Base64Url.EncodeToString(bytes);
    }
}
