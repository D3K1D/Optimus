namespace OptimizationTool.Engine;

/// <summary>
/// Administrator rights for real (contracts/m9-ai-powers.md §20.10). One release switch decides whether the two host
/// flags (--enable-admin-actions, --enable-firewall-handler) still gate administrator actions and administrator checks, or
/// whether they are available on every start. Every flag check in the host reads through <see cref="Resolve"/>; nothing
/// else reads the flags. What stays either way: do.admin off by default and never pre-selected, checked at insert and at
/// approve, the native approval, Windows' UAC prompt and the helper's own window, and a prompt answered with another
/// administrator account refused.
/// </summary>
public static class AdminRights
{
    /// <summary>
    /// THE release switch. false: the flags gate (test mode sets them). true: administrator actions and checks are available
    /// on every start, available.admin is true, and the flags are accepted and ignored.
    /// </summary>
    public const bool AdminRightsReleased = true;

    /// <summary>
    /// The one seam: what this host may use, from the switch and the flags. <paramref name="released"/> overrides the
    /// compiled switch (tests cover both values without rebuilding); null takes <see cref="AdminRightsReleased"/>.
    /// </summary>
    public static AdminGates Resolve(bool adminActionsFlag, bool firewallFlag, bool? released = null) =>
        released ?? AdminRightsReleased
            ? new AdminGates(Released: true, AdminActions: true, FirewallHandler: true)
            : new AdminGates(Released: false, AdminActions: adminActionsFlag, FirewallHandler: firewallFlag);
}

/// <summary>
/// The resolved gates. <see cref="AdminActions"/>: the administrator actions and the administrator checks;
/// <see cref="FirewallHandler"/>: firewall.enable_public.
/// </summary>
public sealed record AdminGates(bool Released, bool AdminActions, bool FirewallHandler);
