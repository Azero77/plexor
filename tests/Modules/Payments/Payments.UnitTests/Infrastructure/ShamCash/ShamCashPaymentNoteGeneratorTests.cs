using System.Text.RegularExpressions;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using FluentAssertions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashPaymentNoteGeneratorTests
{
    [Theory]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_encoder_matches_rfc_4648_vectors_without_padding(string input, string expected)
    {
        var actual = ShamCashPaymentNoteGenerator.EncodeBase32UpperNoPadding(
            System.Text.Encoding.UTF8.GetBytes(input));

        actual.Should().Be(expected);
    }

    [Fact]
    public void Generates_deterministic_unpredictable_az1_prefixed_note_from_hmac_and_session_id()
    {
        var sessionA = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var sessionB = Guid.Parse("11111111-2222-3333-4444-555555555556");

        var noteA1 = ShamCashPaymentNoteGenerator.Generate("note-secret-1", sessionA);
        var noteA2 = ShamCashPaymentNoteGenerator.Generate("note-secret-1", sessionA);
        var noteB = ShamCashPaymentNoteGenerator.Generate("note-secret-1", sessionB);
        var noteDifferentKey = ShamCashPaymentNoteGenerator.Generate("note-secret-2", sessionA);

        noteA1.Should().Be(noteA2);
        noteA1.Should().MatchRegex("^AZ1-[A-Z2-7]{10}$");
        noteA1.Should().NotBe(noteB);
        noteA1.Should().NotBe(noteDifferentKey);
        Regex.IsMatch(noteA1, "=").Should().BeFalse();
    }

    [Fact]
    public void Rejects_empty_note_key_or_empty_checkout_session_id()
    {
        var actEmptyKey = () => ShamCashPaymentNoteGenerator.Generate("   ", Guid.NewGuid());
        var actEmptySession = () => ShamCashPaymentNoteGenerator.Generate("note-secret-1", Guid.Empty);

        actEmptyKey.Should().Throw<ArgumentException>();
        actEmptySession.Should().Throw<ArgumentException>();
    }
}
