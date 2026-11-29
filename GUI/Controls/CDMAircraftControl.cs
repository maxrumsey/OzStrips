using System;
using System.Windows.Forms;
using MaxRumsey.OzStripsPlugin.GUI.Shared;

namespace MaxRumsey.OzStripsPlugin.GUI.Controls;

/// <summary>
/// Presents information about the current CDM result to the user.
/// </summary>
public partial class CDMAircraftControl : UserControl
{
    private readonly string _adCode;
    private readonly Guid _aircraftId;

    /// <summary>
    /// Initializes a new instance of the <see cref="CDMAircraftControl"/> class.
    /// </summary>
    /// <param name="cdmDTO">CDM DTO object.</param>
    /// <param name="adCode">Aerodrome code.</param>
    public CDMAircraftControl(CDMResultDTO cdmDTO, string adCode)
    {
        InitializeComponent();

        _adCode = adCode;
        var aircraft = cdmDTO.Aircraft ?? throw new ArgumentException("CDM result has no aircraft.", nameof(cdmDTO));
        _aircraftId = aircraft.ID;

        // Without an ID there is no aircraft page to link to.
        bt_web.Enabled = _aircraftId != Guid.Empty;

        var slotPTOT = cdmDTO.Slot?.PTOT;

        var slotText = "##:##Z";

        if (slotPTOT is not null && !Util.IsUnsetTime(slotPTOT.Value))
        {
            slotText = GetUserFriendlyDateTime(slotPTOT.Value);
        }

        lb_acid.Text += aircraft.Key.Callsign;

        lb_items.Items.Add($"CTOT: {GetUserFriendlyDateTime(cdmDTO.CTOT)}");
        lb_items.Items.Add($"TSAT: {GetUserFriendlyDateTime(cdmDTO.TSAT)}");
        lb_items.Items.Add("------------");

        lb_items.Items.Add($"TOBT: {GetUserFriendlyDateTime(aircraft.TOBT)}");
        lb_items.Items.Add($"AOBT: {GetUserFriendlyDateTime(aircraft.AOBT)}");
        lb_items.Items.Add($"ATOT: {GetUserFriendlyDateTime(aircraft.ATOT)}");
        lb_items.Items.Add($"SLOT EOBT: {slotText}");
        lb_items.Items.Add("------------");
        lb_items.Items.Add($"State: {aircraft.State.ToString()}");
        lb_items.Items.Add($"Current Priority: {aircraft.SlotType.ToString()}");
        lb_items.Items.Add($"Projected Final Priority: {cdmDTO.FinalSlotType.ToString()}");
    }

    private static string GetUserFriendlyDateTime(DateTimeOffset time)
    {
        if (!Util.IsUnsetTime(time))
        {
            return time.ToUniversalTime().ToString("HH:mmZ", System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            return "##:##Z";
        }
    }

    private void OpenWebDash(object sender, EventArgs e)
    {
        System.Diagnostics.Process.Start($"{OzStripsConfig.cdmsite}{_adCode}/{_aircraftId}");
    }
}
