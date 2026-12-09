using System.Globalization;

namespace Doorman.Providers.Tests;

public sealed class ValueNormalizerTests
{
    [Fact]
    public void Null_And_DBNull_BecomeNull()
    {
        Assert.Null(ValueNormalizer.Normalize(null));
        Assert.Null(ValueNormalizer.Normalize(DBNull.Value));
    }

    [Theory]
    [InlineData(5, 5L)]
    [InlineData((short)-3, -3L)]
    [InlineData((byte)200, 200L)]
    [InlineData(123456789012L, 123456789012L)]
    [InlineData((uint)4000000000, 4000000000L)]
    public void Integers_BecomeLong(object input, long expected)
    {
        Assert.Equal(expected, ValueNormalizer.Normalize(input));
    }

    [Fact]
    public void Bool_StaysBool()
    {
        Assert.Equal(true, ValueNormalizer.Normalize(true));
    }

    [Fact]
    public void Decimal_StaysDecimal()
    {
        Assert.Equal(12.50m, ValueNormalizer.Normalize(12.50m));
    }

    [Fact]
    public void Double_AndFloat_BecomeDouble()
    {
        Assert.Equal(1.5, ValueNormalizer.Normalize(1.5));
        Assert.Equal(2.5, ValueNormalizer.Normalize(2.5f));
    }

    [Fact]
    public void NonFiniteDouble_BecomesText()
    {
        Assert.Equal("NaN", ValueNormalizer.Normalize(double.NaN));
        Assert.Equal("Infinity", ValueNormalizer.Normalize(double.PositiveInfinity));
    }

    [Fact]
    public void DateTimes_AndTimeSpan_AreKept()
    {
        var date = new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Unspecified);
        var offset = new DateTimeOffset(2026, 11, 27, 10, 30, 0, TimeSpan.FromHours(-3));
        var span = TimeSpan.FromMinutes(90);

        Assert.Equal(date, ValueNormalizer.Normalize(date));
        Assert.Equal(offset, ValueNormalizer.Normalize(offset));
        Assert.Equal(span, ValueNormalizer.Normalize(span));
    }

    [Fact]
    public void Guid_BecomesText()
    {
        var guid = Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301");

        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", ValueNormalizer.Normalize(guid));
    }

    [Fact]
    public void ByteArray_BecomesSizePlaceholder_AndNeverTheBytes()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        Assert.Equal("<binary 10 bytes>", ValueNormalizer.Normalize(bytes));
        Assert.Equal("<binary 0 bytes>", ValueNormalizer.BinaryPlaceholder(0));
    }

    [Fact]
    public void CharArray_BecomesString()
    {
        Assert.Equal("abc", ValueNormalizer.Normalize(new[] { 'a', 'b', 'c' }));
    }

    [Fact]
    public void ShortText_IsUnchanged()
    {
        Assert.Equal("hello", ValueNormalizer.Normalize("hello"));
    }

    [Fact]
    public void TextOfExactly4000Characters_IsNotCut()
    {
        var text = new string('x', ValueNormalizer.MaxTextLength);

        Assert.Equal(text, ValueNormalizer.Normalize(text));
    }

    [Fact]
    public void TextLongerThan4000Characters_IsCutAndEndsWithEllipsis()
    {
        var text = new string('a', 4000) + new string('b', 2500);

        var result = Assert.IsType<string>(ValueNormalizer.Normalize(text));

        Assert.Equal(4001, result.Length);
        Assert.Equal(new string('a', 4000) + "…", result);
        Assert.EndsWith("…", result, StringComparison.Ordinal);
    }

    [Fact]
    public void CharArrayLongerThan4000_IsCutToo()
    {
        var chars = new string('z', 4500).ToCharArray();

        var result = Assert.IsType<string>(ValueNormalizer.Normalize(chars));

        Assert.Equal(4001, result.Length);
        Assert.EndsWith("…", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderSpecificValue_BecomesItsText()
    {
        var value = new CustomValue();

        Assert.Equal("custom-text", ValueNormalizer.Normalize(value));
    }

    [Fact]
    public void Ulong_AboveLongRange_BecomesDecimal()
    {
        Assert.Equal(18446744073709551615m, ValueNormalizer.Normalize(ulong.MaxValue));
        Assert.Equal(42L, ValueNormalizer.Normalize(42UL));
    }

    private sealed class CustomValue
    {
        public override string ToString() => "custom-text";
    }
}
