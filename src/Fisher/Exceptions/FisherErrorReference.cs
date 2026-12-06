using JasperFx;

namespace Fisher.Exceptions;

/// <summary>
///     fisher#719 (marten#6223, jasperfx#1341). Where Fisher's own exceptions link to: one page per exception under
///     https://fisher.jasperfx.net/errors/, set as <see cref="Exception.HelpLink" /> and appended to the message as its
///     last line by <see cref="ExceptionHelpLink.AppendTo" />, so the link survives into a log line or a dead letter.
/// </summary>
/// <remarks>
///     Only the exceptions Fisher owns. The ones shared through JasperFx and JasperFx.Events link to the shared pages
///     on shared-libs.jasperfx.net, which Fisher does not duplicate. Fisher's two tenant exceptions subclass shared ones
///     with wording of their own, so they link here instead, as Marten's reparented
///     <c>DefaultTenantUsageDisabledException</c> does.
/// </remarks>
internal static class FisherErrorReference
{
    public const string Root = "https://fisher.jasperfx.net/errors/";

    public const string UnknownTenant = Root + "unknown-tenant-exception";
    public const string DisabledTenant = Root + "disabled-tenant-exception";
    public const string TenantMigration = Root + "tenant-migration-exception";
    public const string UnknownNaturalKey = Root + "unknown-natural-key-exception";
}
