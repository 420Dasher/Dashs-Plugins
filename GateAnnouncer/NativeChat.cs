using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;

namespace GateAnnouncer;

internal sealed record Destination(string Key, string Name, string Command, string Route, bool Available = true);

internal enum CrossWorldSlotState
{
    ProxyUnavailable,
    NoSlotName,
    NoMatchingRecord,
    NoMembership,
    NoFoundationTime,
    AmbiguousRecords,
    Verified,
}

internal static unsafe class NativeChat
{
    internal const int CrossWorldSlotCount = 8;

    internal static List<Destination> GetDestinations(bool onHomeWorld)
    {
        var destinations = new List<Destination>
        {
            new("say", "Say", "/say", "say"),
            new("yell", "Yell", "/yell", "yell"),
            new("shout", "Shout", "/shout", "shout"),
        };

        var group = GroupManager.Instance();
        var party = group == null ? null : group->GetGroupWithCheck();
        var crossWorld = InfoProxyCrossRealm.Instance();
        var partyId = party != null && party->MemberCount > 1 ? party->PartyId : 0;
        ulong crossWorldLeader = 0;
        if (crossWorld != null && crossWorld->IsInCrossRealmParty && InfoProxyCrossRealm.GetPartyMemberCount() > 1
            && crossWorld->LocalPlayerGroupIndex < crossWorld->CrossRealmGroups.Length)
        {
            foreach (ref var member in crossWorld->CrossRealmGroups[crossWorld->LocalPlayerGroupIndex].GroupMembers)
            {
                if (!member.IsPartyLeader)
                    continue;
                crossWorldLeader = member.ContentId;
                break;
            }
        }
        destinations.Add(new("party", "Party", "/party", $"party:{partyId}:{crossWorldLeader}",
            partyId != 0 || crossWorldLeader != 0));

        var company = InfoProxyFreeCompany.Instance();
        if (company != null && company->Id != 0 && !string.IsNullOrWhiteSpace(company->NameString))
        {
            var key = $"fc:{company->Id}";
            destinations.Add(new(key, company->NameString, "/fc", key, onHomeWorld));
        }

        var linkshells = InfoProxyLinkshell.Instance();
        var crossWorldLinkshells = InfoProxyCrossWorldLinkshell.Instance();
        for (var slot = 0; slot < CrossWorldSlotCount; slot++)
        {
            if (linkshells != null)
            {
                var shell = linkshells->GetLinkshellInfo((uint)slot);
                if (shell != null && shell->Id != 0)
                {
                    var name = linkshells->GetLinkshellName(shell->Id).ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var key = $"ls:{shell->Id}";
                        destinations.Add(new(key, name, $"/l{slot + 1}", key, onHomeWorld));
                    }
                }
            }

            var state = ReadCrossWorldSlot(crossWorldLinkshells, slot, out var crossWorldName, out var founded);
            if (state is CrossWorldSlotState.ProxyUnavailable or CrossWorldSlotState.NoSlotName)
                continue;

            // API 15 exposes the name and foundation timestamp, but no community ID.
            if (state == CrossWorldSlotState.Verified)
            {
                var key = $"cwls:{founded}:{crossWorldName}";
                destinations.Add(new(key, crossWorldName, $"/cwl{slot + 1}", key));
            }
            else
            {
                var key = $"cwls-unverified:{slot}";
                destinations.Add(new(key, $"{crossWorldName} (unverified)", $"/cwl{slot + 1}", key, Available: false));
            }
        }

        // If native records ever return an ambiguous identity, neither slot is safe to use.
        var ambiguous = destinations.GroupBy(x => x.Key).Where(grouping => grouping.Count() > 1)
            .Select(grouping => grouping.Key).ToHashSet();
        return destinations.Where(x => !ambiguous.Contains(x.Key)).ToList();
    }

    internal static void ReadCrossWorldSlotStates(Span<CrossWorldSlotState> states)
    {
        var proxy = InfoProxyCrossWorldLinkshell.Instance();
        for (var slot = 0; slot < states.Length; slot++)
            states[slot] = ReadCrossWorldSlot(proxy, slot, out _, out _);
    }

    private static CrossWorldSlotState ReadCrossWorldSlot(InfoProxyCrossWorldLinkshell* proxy, int slot,
        out string name, out uint founded)
    {
        name = "";
        founded = 0;
        if (proxy == null)
            return CrossWorldSlotState.ProxyUnavailable;

        var nativeName = proxy->GetCrossworldLinkshellName((uint)slot);
        name = nativeName == null ? "" : nativeName->ToString();
        if (string.IsNullOrWhiteSpace(name))
            return CrossWorldSlotState.NoSlotName;

        var matchingName = false;
        var matchingMember = false;
        foreach (ref var shell in proxy->CrossWorldLinkshells)
        {
            if (shell.Name.ToString() != name)
                continue;
            matchingName = true;
            if (shell.MembershipType == 0)
                continue;
            matchingMember = true;
            if (shell.FoundationTime == 0)
                continue;
            if (founded != 0)
                return CrossWorldSlotState.AmbiguousRecords;
            founded = shell.FoundationTime;
        }

        if (founded != 0)
            return CrossWorldSlotState.Verified;
        if (matchingMember)
            return CrossWorldSlotState.NoFoundationTime;
        return matchingName ? CrossWorldSlotState.NoMembership : CrossWorldSlotState.NoMatchingRecord;
    }

    internal static bool IsReady()
    {
        var ui = UIModule.Instance();
        var shell = RaptureShellModule.Instance();
        return ui != null && shell != null && !shell->IsTextCommandUnavailable;
    }

    internal static void Submit(string command, byte[] announcement)
    {
        var ui = UIModule.Instance();
        if (ui == null)
            throw new InvalidOperationException("The native chat input is unavailable.");

        Span<byte> input = stackalloc byte[500];
        var prefixLength = Encoding.ASCII.GetBytes(command, input);
        var length = prefixLength + 1 + announcement.Length;
        if (length >= input.Length || announcement.AsSpan().Contains((byte)0))
            throw new InvalidOperationException("The encoded chat entry exceeds the native input limit or contains a NUL.");
        input[prefixLength] = (byte)' ';
        announcement.CopyTo(input[(prefixLength + 1)..]);
        input[length] = 0;
        var native = new Utf8String(input[..(length + 1)]);
        try
        {
            ui->ProcessChatBoxEntry(&native);
        }
        finally
        {
            native.Dtor();
        }
    }
}
