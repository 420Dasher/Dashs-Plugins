using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Shell;

namespace GateAnnouncer;

internal sealed record Destination(string Key, string Name, string Command, string Route, bool Available = true);

internal static unsafe class NativeChat
{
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
        for (var slot = 0; slot < 8; slot++)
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

            if (crossWorldLinkshells != null)
            {
                var channelName = crossWorldLinkshells->GetCrossworldLinkshellName((uint)slot);
                var name = channelName == null ? "" : channelName->ToString();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                uint founded = 0;
                foreach (ref var shell in crossWorldLinkshells->CrossWorldLinkshells)
                {
                    if (shell.MembershipType == 0 || shell.FoundationTime == 0 || shell.Name.ToString() != name)
                        continue;
                    if (founded != 0)
                    {
                        founded = 0;
                        break;
                    }
                    founded = shell.FoundationTime;
                }
                // API 15 exposes the name and foundation timestamp, but no community ID.
                if (founded != 0)
                {
                    var key = $"cwls:{founded}:{name}";
                    destinations.Add(new(key, name, $"/cwl{slot + 1}", key));
                }
                else
                {
                    var key = $"cwls-unverified:{slot}";
                    destinations.Add(new(key, $"{name} (unverified)", $"/cwl{slot + 1}", key, Available: false));
                }
            }
        }

        // If native records ever return an ambiguous identity, neither slot is safe to use.
        var ambiguous = destinations.GroupBy(x => x.Key).Where(grouping => grouping.Count() > 1)
            .Select(grouping => grouping.Key).ToHashSet();
        return destinations.Where(x => !ambiguous.Contains(x.Key)).ToList();
    }

    internal static void OpenCrossWorldLinkshells()
    {
        var agent = AgentCrossWorldLinkshell.Instance();
        if (agent != null)
            agent->Show();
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
