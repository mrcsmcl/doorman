namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway;

/// <summary>Content masking: CPF, CNPJ, e-mail and phone, with and without formatting, and false positives.</summary>
public sealed class ContentMaskerTests
{
    private const SensitiveValueKind All =
        SensitiveValueKind.Cpf | SensitiveValueKind.Cnpj | SensitiveValueKind.Email | SensitiveValueKind.Phone;

    // Fictional documents with generated check digits.
    private static string Cpf(string nine)
    {
        var d = nine.Select(c => c - '0').ToList();
        d.Add(Digit(d, 10));
        d.Add(Digit(d, 11));
        return string.Concat(d);
    }

    private static int Digit(List<int> d, int weight)
    {
        var rest = d.Select((x, i) => x * (weight - i)).Sum() % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    private static string Cnpj(string twelve)
    {
        var d = twelve.Select(c => c - '0').ToList();
        d.Add(CnpjDigit(d));
        d.Add(CnpjDigit(d));
        return string.Concat(d);
    }

    private static int CnpjDigit(List<int> d)
    {
        var sum = 0;
        var weight = 2;
        for (var i = d.Count - 1; i >= 0; i--)
        {
            sum += d[i] * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var rest = sum % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    private static string FormatCpf(string c) => $"{c[..3]}.{c[3..6]}.{c[6..9]}-{c[9..]}";

    private static string FormatCnpj(string c) => $"{c[..2]}.{c[2..5]}.{c[5..8]}/{c[8..12]}-{c[12..]}";

    [Fact]
    public void Cpf_formatted_and_digits_only_are_masked_keeping_the_shape()
    {
        var cpf = Cpf("123456789");
        Assert.Equal("***.***.***-**", ContentMasker.MaskText(FormatCpf(cpf), All));
        Assert.Equal("***********", ContentMasker.MaskText(cpf, All));
        Assert.Equal("CPF: ***.***.***-**, ok", ContentMasker.MaskText($"CPF: {FormatCpf(cpf)}, ok", All));
    }

    [Fact]
    public void Cnpj_formatted_and_digits_only_are_masked_keeping_the_shape()
    {
        var cnpj = Cnpj("112223330001");
        Assert.Equal("**.***.***/****-**", ContentMasker.MaskText(FormatCnpj(cnpj), All));
        Assert.Equal("**************", ContentMasker.MaskText(cnpj, All));
    }

    [Fact]
    public void Invalid_check_digits_and_repeated_digits_are_not_masked()
    {
        var cpf = Cpf("123456789");
        var wrong = cpf[..10] + (cpf[10] == '0' ? '1' : '0');
        Assert.Null(ContentMasker.MaskText(wrong, All));
        Assert.Null(ContentMasker.MaskText("11111111111", All));
        Assert.Null(ContentMasker.MaskText("00000000000000", All));
        var cnpj = Cnpj("112223330001");
        Assert.Null(ContentMasker.MaskText(cnpj[..13] + (cnpj[13] == '0' ? '1' : '0'), All));
    }

    [Fact]
    public void Longer_digit_runs_and_decimals_around_a_valid_cpf_are_left_alone()
    {
        var cpf = Cpf("123456789");
        Assert.Null(ContentMasker.MaskText("9" + cpf, All));
        Assert.Null(ContentMasker.MaskText(cpf + "5", All));
        Assert.Null(ContentMasker.MaskText(cpf + ".25", All));
        Assert.Null(ContentMasker.MaskText("ID" + cpf, All));
    }

    [Fact]
    public void Dates_timestamps_and_plain_numbers_are_not_masked()
    {
        foreach (var text in new[]
        {
            "2024-05-17", "17/05/2024 13:45:10", "2024-05-17T13:45:10.1234567", "12345678", "1234567890",
            "3.14159265358979", "Order 1234 of 2024", "1234-5678", "R$ 1.234.567,89", "0800 123 4567",
        })
        {
            Assert.Null(ContentMasker.MaskText(text, All));
        }
    }

    [Theory]
    [InlineData("ana@example.com", "***@***")]
    [InlineData("Ana.Souza+x@mail.example.com.br", "***@***")]
    [InlineData("contact: ana_s@example.org; bye", "contact: ***@***; bye")]
    public void Email_is_masked(string input, string expected) =>
        Assert.Equal(expected, ContentMasker.MaskText(input, All));

    [Theory]
    [InlineData("user@localhost")]
    [InlineData("@handle and a@b")]
    [InlineData("price @ 10.50")]
    public void Text_that_only_looks_like_an_email_is_not_masked(string input) =>
        Assert.Null(ContentMasker.MaskText(input, All));

    [Theory]
    [InlineData("(11) 98765-4321", "(**) *****-****")]
    [InlineData("(11)987654321", "(**)*********")]
    [InlineData("(41) 3456-7890", "(**) ****-****")]
    [InlineData("+55 11 98765-4321", "+** ** *****-****")]
    [InlineData("+5511987654321", "+*************")]
    [InlineData("11 98765-4321", "** *****-****")]
    [InlineData("98765-4321", "*****-****")]
    public void Brazilian_phones_with_a_formatting_signal_are_masked(string input, string expected) =>
        Assert.Equal(expected, ContentMasker.MaskText(input, SensitiveValueKind.Phone));

    [Theory]
    [InlineData("11987654321")]
    [InlineData("987654321")]
    [InlineData("12345-6789")]
    [InlineData("1234567890123")]
    public void Digit_runs_and_impossible_phones_are_not_masked(string input) =>
        Assert.Null(ContentMasker.MaskText(input, SensitiveValueKind.Phone));

    [Fact]
    public void Only_the_enabled_kinds_are_masked()
    {
        var text = $"{FormatCpf(Cpf("123456789"))} ana@example.com";
        Assert.Equal($"{FormatCpf(Cpf("123456789"))} ***@***", ContentMasker.MaskText(text, SensitiveValueKind.Email));
        Assert.Equal("***.***.***-** ana@example.com", ContentMasker.MaskText(text, SensitiveValueKind.Cpf));
        Assert.Null(ContentMasker.MaskText(text, SensitiveValueKind.None));
    }

    [Fact]
    public void Several_matches_in_one_text_are_all_masked()
    {
        var text = $"{FormatCpf(Cpf("123456789"))} / {FormatCnpj(Cnpj("112223330001"))} / ana@example.com / (11) 98765-4321";
        Assert.Equal("***.***.***-** / **.***.***/****-** / ***@*** / (**) *****-****", ContentMasker.MaskText(text, All));
    }

    [Fact]
    public void Numeric_cells_are_padded_with_leading_zeros_before_checking()
    {
        var cpf = Cpf("012345678"); // loses its first zero as a number
        var asNumber = long.Parse(cpf);
        Assert.Equal(10, asNumber.ToString().Length);
        Assert.Equal("***********", ContentMasker.MaskNumber(asNumber, All));
        Assert.Equal("***********", ContentMasker.MaskNumber((decimal)asNumber, All));

        var full = long.Parse(Cpf("123456789"));
        Assert.Equal("***********", ContentMasker.MaskNumber(full, All));

        var cnpj = long.Parse(Cnpj("001122330001"));
        Assert.Equal("**************", ContentMasker.MaskNumber(cnpj, All));
    }

    [Fact]
    public void Ordinary_numbers_are_not_masked()
    {
        Assert.Null(ContentMasker.MaskNumber(12345L, All));
        Assert.Null(ContentMasker.MaskNumber(191L, All)); // would be a CNPJ only with 11 leading zeros
        Assert.Null(ContentMasker.MaskNumber(12345678901L, All)); // 11 digits, invalid check digits
        Assert.Null(ContentMasker.MaskNumber(12.5m, All));
        Assert.Null(ContentMasker.MaskNumber(1.5d, All));
        Assert.Null(ContentMasker.MaskNumber(-123456789L, All));
        Assert.Null(ContentMasker.MaskNumber(long.Parse(Cpf("123456789")), SensitiveValueKind.Email));
        Assert.Null(ContentMasker.MaskNumber(long.Parse(Cpf("123456789")), SensitiveValueKind.Cnpj));
    }

    [Fact]
    public void Apply_masks_by_content_in_any_column_and_lists_those_columns()
    {
        var cpf = FormatCpf(Cpf("123456789"));
        var input = new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("OBS", "VARCHAR2"), new ColumnInfo("NOME", "VARCHAR2")],
            Rows = [[1L, $"doc {cpf}", "Ana"], [2L, "nothing", "Bia"], [3L, null, null]],
        };

        var result = ColumnMasker.Apply(input, ConnectionRules.DefaultMaskedColumnPatterns, All);

        Assert.Equal(new object?[] { 1L, "doc ***.***.***-**", "***" }, result.Rows[0]);
        Assert.Equal(new object?[] { 2L, "nothing", "***" }, result.Rows[1]);
        Assert.Equal(new object?[] { 3L, null, null }, result.Rows[2]);
        Assert.Equal(new[] { "NOME", "OBS" }, result.MaskedColumns);
        Assert.Equal($"doc {cpf}", input.Rows[0][1]); // input untouched
    }

    [Fact]
    public void Apply_without_kinds_behaves_as_before()
    {
        var input = new QueryResult
        {
            Columns = [new ColumnInfo("OBS", "VARCHAR2")],
            Rows = [[FormatCpf(Cpf("123456789"))]],
        };

        var result = ColumnMasker.Apply(input, ConnectionRules.DefaultMaskedColumnPatterns);

        Assert.Empty(result.MaskedColumns);
        Assert.Same(input.Rows, result.Rows);
    }
}
