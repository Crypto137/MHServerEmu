using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Network;
using MHServerEmu.Games.GameData;

namespace MHServerEmu.Games.Social.Parties
{
    public class PartyMemberInfo
    {
        public ulong PlayerDbId { get; private set; }
        public string PlayerName { get; private set; }
        public HashSet<PrototypeId> Boosts { get; } = new();    // the client uses a sorted map here
        public ulong ConsoleAccountId { get; private set; }
        public ulong SecondaryConsoleAccountId { get; private set; }
        public string SecondaryPlayerName { get; private set; }

        public PartyMemberInfo()
        {
        }

        public override string ToString()
        {
            return $"{PlayerName}, PlayerDbGuid=0x{PlayerDbId:X}";
        }

        public void SetFromMsg(in PartyApi.PartyMemberInfo message)
        {
            PlayerDbId = message.PlayerDbId;
            PlayerName = message.PlayerName;
            ConsoleAccountId = message.ConsoleAccountId != null ? message.ConsoleAccountId.Value : 0;
            SecondaryConsoleAccountId = message.SecondaryConsoleAccountId != null ? message.SecondaryConsoleAccountId.Value : 0;
            SecondaryPlayerName = message.SecondaryPlayerName != null ? message.SecondaryPlayerName : string.Empty;

            Boosts.Clear();
            if (message.Boosts != null)
            {
                foreach (ulong boostGuid in message.Boosts)
                {
                    PrototypeId boostRef = GameDatabase.GetDataRefByPrototypeGuid((PrototypeGuid)boostGuid);
                    if (!Verify.IsTrue(boostRef != PrototypeId.Invalid))
                        continue;

                    Boosts.Add(boostRef);
                }
            }
        }
    }
}
