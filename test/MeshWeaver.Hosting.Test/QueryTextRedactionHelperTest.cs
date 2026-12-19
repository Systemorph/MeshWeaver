using MeshWeaver.Hosting.Persistence.Query;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <c>QueryTextRedaction.Redact</c>: the query fan-in echoes this text into its fault message, its
/// timeout report and its warnings. The text keeps the query's shape, but never the value of a
/// personal predicate or a bare e-mail address.
/// </summary>
public class QueryTextRedactionHelperTest
{
    [Theory]
    [InlineData(
        "nodeType:User partitions:all content.email:someone@example.com",
        "nodeType:User partitions:all content.email:<redacted>")]
    [InlineData(
        "content.email:\"someone@example.com\" nodeType:User",
        "content.email:<redacted> nodeType:User")]
    [InlineData("content.email:'someone@example.com'", "content.email:<redacted>")]
    [InlineData(
        "content.email:(a@example.com,b@example.org) nodeType:User",
        "content.email:<redacted> nodeType:User")]
    [InlineData("content.email:[a@example.com,b@example.org]", "content.email:<redacted>")]
    [InlineData("(content.email:someone@example.com)", "(content.email:<redacted>)")]
    [InlineData(
        "-content.email:someone@example.com nodeType:User",
        "-content.email:<redacted> nodeType:User")]
    [InlineData("content.email:*@example.com", "content.email:<redacted>")]
    [InlineData(
        "nodeType:User content.Email:Someone@Example.com",
        "nodeType:User content.Email:<redacted>")]
    [InlineData("content.emailAddress:someone@example.com", "content.emailAddress:<redacted>")]
    [InlineData("content.e-mail:someone@example.com", "content.e-mail:<redacted>")]
    [InlineData("email:someone@example.com", "email:<redacted>")]
    [InlineData("content.phone:12345", "content.phone:<redacted>")]
    [InlineData("content.mobile:0790000000", "content.mobile:<redacted>")]
    [InlineData(
        "content.email:a@example.com | content.email:b@example.org",
        "content.email:<redacted> | content.email:<redacted>")]
    public void APersonalPredicate_KeepsItsField_AndLosesItsValue(string query, string expected)
        => Assert.Equal(expected, QueryTextRedaction.Redact(query));

    [Theory]
    [InlineData(
        "autocomplete 'someone@example.com' under 'User'",
        "autocomplete '<redacted>' under 'User'")]
    [InlineData("nodeType:User someone@example.com", "nodeType:User <redacted>")]
    [InlineData("name:someone@example.com", "name:<redacted>")]
    public void ABareEmailAddress_IsReplaced_WhereverItStands(string query, string expected)
        => Assert.Equal(expected, QueryTextRedaction.Redact(query));

    [Theory]
    [InlineData("nodeType:Markdown namespace:Doc/Architecture scope:descendants name:*stall*")]
    [InlineData("path:@/Doc/Architecture nodeType:Markdown")]
    [InlineData("content.emailVerified:true nodeType:User")]
    [InlineData("content.mailbox:archive content.hotmail:x")]
    public void AQueryWithoutPersonalData_IsUnchanged(string query)
        => Assert.Equal(query, QueryTextRedaction.Redact(query));

    [Fact]
    public void NullAndEmpty_AreReturnedAsTheyAre()
    {
        Assert.Null(QueryTextRedaction.Redact(null));
        Assert.Equal(string.Empty, QueryTextRedaction.Redact(string.Empty));
    }
}
