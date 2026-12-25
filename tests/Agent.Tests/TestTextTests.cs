using System.Text;
using Mutato.Cli;
using Mutato.HostContract;

namespace Agent.Tests;

/// <summary>
/// A test's name holds its arguments, and a string argument can be a lone surrogate, which UTF-8 can't carry. Names
/// and messages are written with the surrogate escaped, and hashed into uids with it kept apart from any other.
/// </summary>
public class TestTextTests
{
    [Test]
    [Arguments("Length(\uD800)", @"Length(\uD800)")]
    [Arguments("Length(\uDC00)", @"Length(\uDC00)")]
    [Arguments("Length(\uDC00\uD800)", @"Length(\uDC00\uD800)")] // a low then a high is two lone halves, not a pair
    [Arguments("end\uD83D", @"end\uD83D")]
    [Arguments("\uD800\uD800x", @"\uD800\uD800x")]
    public async Task A_lone_surrogate_is_spelled_as_its_escape(string text, string expected)
    {
        await Assert.That(TestText.EscapeLoneSurrogates(text)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Length(abc)")]
    [Arguments("Length(😀)")] // a surrogate pair is a character like any other
    [Arguments("")]
    public async Task Text_without_a_lone_surrogate_is_left_as_it_is(string text)
    {
        await Assert.That(TestText.EscapeLoneSurrogates(text)).IsSameReferenceAs(text);
        await Assert.That(TestText.HashBytes(text)).IsEquivalentTo(Encoding.UTF8.GetBytes(text));
    }

    [Test]
    [Arguments("\e[41m\e[37m  This is not tsc \e[0m", "  This is not tsc ")]
    [Arguments("run \e[1mnpm\e[0m, \e[38;5;208mthen\e[39m", "run npm, then")]
    [Arguments("\e]8;;https://a.test\e\\link\e]8;;\a", "link")]
    [Arguments("reset\e(B\e[m.", "reset.")]
    [Arguments("cut \e[", "cut [")]
    [Arguments("a\eHello", "aHello")]
    [Arguments("array[0] [31m", "array[0] [31m")]
    public async Task Terminal_escapes_are_left_out_and_the_text_around_them_kept(string text, string expected)
    {
        await Assert.That(TestText.StripTerminalEscapes(text)).IsEqualTo(expected);
    }

    [Test]
    public async Task Names_that_differ_only_in_their_lone_surrogates_hash_apart()
    {
        // UTF-8 turns both into the same replacement character, so both rows of a theory would get one uid.
        await Assert.That(Encoding.UTF8.GetBytes("Rows(\uD800)")).IsEquivalentTo(
            Encoding.UTF8.GetBytes("Rows(\uDC00)"));

        await Assert.That(TestText.HashBytes("Rows(\uD800)")).IsNotEquivalentTo(TestText.HashBytes("Rows(\uDC00)"));
        await Assert.That(TestText.HashBytes("Rows(\uD800)")).IsNotEquivalentTo(
            TestText.HashBytes($"Rows({(char)0xFFFD})"));
        await Assert.That(StableUids.Of("Rows(\uD800)")).IsNotEqualTo(StableUids.Of("Rows(\uDC00)"));
        await Assert.That(NUnitSuite.UidOf("T.Rows(\uD800)", 1)).IsNotEqualTo(NUnitSuite.UidOf("T.Rows(\uDC00)", 1));
    }

    [Test]
    public async Task A_lone_surrogate_hashes_as_its_three_byte_encoding()
    {
        await Assert.That(TestText.HashBytes("a\uD800b")).IsEquivalentTo(new byte[] { 0x61, 0xED, 0xA0, 0x80, 0x62 });
        await Assert.That(TestText.HashBytes("\uDFFF😀"))
            .IsEquivalentTo(new byte[] { 0xED, 0xBF, 0xBF, 0xF0, 0x9F, 0x98, 0x80 });
    }

    [Test]
    public async Task The_workers_encoding_writes_a_lone_surrogate_instead_of_throwing()
    {
        await Assert.That(() => new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes("\uD800"))
            .Throws<EncoderFallbackException>();

        await Assert.That(WorkerProtocol.Utf8.GetBytes("a\uD800")).IsEquivalentTo(new byte[]
        {
            0x61,
            0xEF,
            0xBF,
            0xBD
        });
        await Assert.That(WorkerProtocol.Utf8.GetPreamble()).IsEmpty();
    }
}
