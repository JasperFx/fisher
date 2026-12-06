using Fisher.Exceptions;
using Fisher.Storage;
using JasperFx;

namespace Fisher.Tests.Exceptions;

/// <summary>
///     fisher#719 (marten#6223, jasperfx#1341). Fisher's own exceptions link to their page in Fisher's error reference,
///     through <c>HelpLink</c> and as the last line of the message, and every page they link to exists.
/// </summary>
public class error_reference_links
{
    public static IEnumerable<object[]> Exceptions()
    {
        yield return [new UnknownTenantException("blue", ["red", "green"]), "unknown-tenant-exception"];
        yield return [new DisabledTenantException("blue"), "disabled-tenant-exception"];
        yield return
        [
            new TenantMigrationException(["red"],
                new Dictionary<string, Exception> { ["blue"] = new InvalidOperationException("disk full") }),
            "tenant-migration-exception"
        ];
        yield return [new UnknownNaturalKeyException(typeof(string), "ORD-1"), "unknown-natural-key-exception"];
    }

    [Theory]
    [MemberData(nameof(Exceptions))]
    public void links_to_its_error_reference_page(Exception exception, string slug)
    {
        var link = "https://fisher.jasperfx.net/errors/" + slug;

        exception.HelpLink.ShouldBe(link);
        exception.Message.ShouldEndWith(Environment.NewLine + ExceptionHelpLink.SeeLine(link));

        // Never twice, however often the message is read
        exception.Message.ShouldBe(exception.Message);
        exception.Message.Split(ExceptionHelpLink.SeeLine(link)).Length.ShouldBe(2);

        File.Exists(Path.Combine(DocsErrorsFolder(), slug + ".md")).ShouldBeTrue($"docs/errors/{slug}.md");
    }

    [Fact]
    public void the_tenant_exceptions_keep_fishers_wording_and_drop_the_shared_link()
    {
        var unknown = new UnknownTenantException("blue", ["red"]);
        unknown.Message.ShouldStartWith("This store has no database for tenant 'blue'. It knows: red.");
        unknown.Message.ShouldNotContain(ExceptionHelpLink.JasperFxErrorReference);

        var disabled = new DisabledTenantException("blue");
        disabled.Message.ShouldContain("Fisher never deletes a tenant's data.");
        disabled.Message.ShouldNotContain(ExceptionHelpLink.JasperFxErrorReference);

        // Still the shared types to a catch
        unknown.ShouldBeAssignableTo<JasperFx.MultiTenancy.UnknownTenantIdException>();
        disabled.ShouldBeAssignableTo<JasperFx.MultiTenancy.DisabledTenantException>();
    }

    private static string DocsErrorsFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "docs", "errors")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("Could not find docs/errors above the test's base directory");
        return Path.Combine(directory.FullName, "docs", "errors");
    }
}
