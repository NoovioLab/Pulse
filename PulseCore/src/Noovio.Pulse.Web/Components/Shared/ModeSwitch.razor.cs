using Microsoft.AspNetCore.Components;
using Noovio.Pulse.Domain;
using Noovio.Pulse.Web.Localization;
using Noovio.Pulse.Web.Resources;

namespace Noovio.Pulse.Web.Components.Shared;

public partial class ModeSwitch
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private MetaModeState ModeState { get; set; } = default!;

    private static IEnumerable<(MetaMode Mode, string Label, string Title)> Modes =>
    [
        (MetaMode.MythicPlus, WebTexts.Mode_MythicPlus, WebTexts.Mode_MythicPlusTitle),
        (MetaMode.Raid, WebTexts.Mode_Raid, WebTexts.Mode_RaidTitle)
    ];
}
