using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class NameRulesTests
{
    [Theory]
    [InlineData("Sales_Publication")]
    [InlineData("Sales Publication 2")]
    public void Valid_publication_names(string name) => Assert.Null(NameRules.ValidatePublicationName(name));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("all")]
    [InlineData("ALL")]
    [InlineData("Sales:Pub")]
    [InlineData("Sales[1]")]
    [InlineData("O'Brien")]
    public void Invalid_publication_names_get_a_reason(string name) => Assert.NotNull(NameRules.ValidatePublicationName(name));

    [Fact]
    public void Publication_names_are_limited_to_128_characters()
    {
        Assert.NotNull(NameRules.ValidatePublicationName(new string('a', 129)));
        Assert.Null(NameRules.ValidatePublicationName(new string('a', 128)));
    }

    [Fact]
    public void Suggested_names_replace_invalid_characters()
    {
        Assert.Equal("Sales_Publication", NameRules.SuggestPublicationName("Sales"));
        Assert.Equal("My_DB__Publication", NameRules.SuggestPublicationName("My:DB'"));
        Assert.Equal("pub-Sales", NameRules.SuggestPublicationName("Sales", "pub-{database}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" Sales")]
    [InlineData("Sales ")]
    public void Invalid_database_names(string? name) => Assert.NotNull(NameRules.ValidateDatabaseName(name));

    [Fact]
    public void Pattern_is_case_insensitive() => Assert.Equal("Sales_Copy", NameRules.ApplyPattern("{DATABASE}_Copy", "Sales"));
}

public class TSqlTests
{
    [Fact]
    public void Quote_name_escapes_closing_brackets() => Assert.Equal("[a]]b]", TSql.QuoteName("a]b"));

    [Fact]
    public void Literal_escapes_quotes_and_handles_null()
    {
        Assert.Equal("N'O''Brien'", TSql.Literal("O'Brien"));
        Assert.Equal("NULL", TSql.Literal(null));
    }
}
