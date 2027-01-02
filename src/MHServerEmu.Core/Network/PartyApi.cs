namespace MHServerEmu.Core.Network
{
    /// <summary>
    /// Provides an implementation of BUE-like party API that is compatible with pre-BUE versions of the game.
    /// </summary>
    public static class PartyApi
    {
        // Enum values need to match the 1.52/1.53 protocol exactly because we cast them for conversion. 

        #region Enums

        public enum GroupingOperationType
        {
            eGOP_Invalid = 0,
            eGOP_InvitePlayer = 1,
            eGOP_AcceptInvite = 2,
            eGOP_DeclineInvite = 3,
            eGOP_JoinPartyWithPSNSessionId = 4,
            eGOP_LeaveParty = 5,
            eGOP_DisbandParty = 6,
            eGOP_ServerNotification = 7,
            eGOP_KickPlayer = 8,
            eGOP_ChangeLeader = 9,
            eGOP_ConvertToRaid = 10,
            eGOP_ConvertToRaidAccept = 11,
            eGOP_ConvertToRaidDecline = 12,
            eGOP_ConvertToParty = 13,
            eGOP_ChangeDifficulty = 14,
        }

        public enum GroupingOperationResult
        {
            eGOPR_Invalid = 0,
            eGOPR_Success = 1,
            eGOPR_NoChange = 2,
            eGOPR_SystemError = 3,
            eGOPR_TargetPlayerNotFound = 4,
            eGOPR_TargetedSelf = 5,
            eGOPR_AlreadyHasInvite = 6,
            eGOPR_NoPendingInvite = 7,
            eGOPR_PartyFull = 8,
            eGOPR_NotLeader = 9,
            eGOPR_NotInParty = 10,
            eGOPR_NotInSameParty = 11,
            eGOPR_PendingPartyDisbanded = 12,
            eGOPR_AlreadyInParty = 14,
            eGOPR_HasNoCheckpoint = 15,
        }

        public enum PartyMemberEvent
        {
            ePME_Invalid = 0,
            ePME_Remove = 1,
            ePME_Add = 2,
            ePME_Update = 3,
        }

        #endregion

        public struct PartyOperationPayload
        {
            public ulong RequestingPlayerDbId;          // required
            public string RequestingPlayerName;         // required
            public ulong? RequestingPlayerPsnAccountId; // optional
	        public ulong? TargetPlayerDbId;             // optional
	        public string TargetPlayerName;             // optional
            public GroupingOperationType Operation;     // required
            public string PsnSessionId;                 // optional
            public ulong? DifficultyTierProtoId;        // optional

            public PartyOperationPayload()
            {
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            public PartyOperationPayload(Gazillion.PartyOperationPayload payload)
            {
                RequestingPlayerDbId = payload.RequestingPlayerDbId;
                RequestingPlayerName = payload.RequestingPlayerName;
                RequestingPlayerPsnAccountId = payload.HasRequestingPlayerPsnAccountId ? payload.RequestingPlayerPsnAccountId : null;
                TargetPlayerDbId = payload.HasTargetPlayerDbId ? payload.TargetPlayerDbId : null;
                TargetPlayerName = payload.HasTargetPlayerName ? payload.TargetPlayerName : null;
                Operation = (GroupingOperationType)payload.Operation;
                PsnSessionId = payload.HasPsnSessionId ? payload.PsnSessionId : null;
                DifficultyTierProtoId = payload.HasDifficultyTierProtoId ? payload.DifficultyTierProtoId : null;
            }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            public readonly Gazillion.PartyOperationPayload ToProtobuf()
            {
                var builder = Gazillion.PartyOperationPayload.CreateBuilder()
                    .SetRequestingPlayerDbId(RequestingPlayerDbId)
                    .SetRequestingPlayerName(RequestingPlayerName)
                    .SetOperation((Gazillion.GroupingOperationType)Operation);

                if (RequestingPlayerPsnAccountId != null)
                    builder.SetRequestingPlayerPsnAccountId(RequestingPlayerPsnAccountId.Value);

                if (TargetPlayerDbId != null)
                    builder.SetTargetPlayerDbId(TargetPlayerDbId.Value);

                if (TargetPlayerName != null)
                    builder.SetTargetPlayerName(TargetPlayerName);

                if (PsnSessionId != null)
                    builder.SetPsnSessionId(PsnSessionId);

                if (DifficultyTierProtoId != null)
                    builder.SetDifficultyTierProtoId(DifficultyTierProtoId.Value);

                return builder.Build();
            }
#endif
        }

        public struct PartyMemberInfo
        {
            public ulong PlayerDbId;                    // required
            public string PlayerName;                   // required
            public List<ulong> Boosts;                  // repeated
            public ulong? ConsoleAccountId;             // optional
            public ulong? SecondaryConsoleAccountId;    // optional
            public string SecondaryPlayerName;          // optional

            public PartyMemberInfo()
            {
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            public readonly Gazillion.PartyMemberInfo ToProtobuf()
            {
                var builder = Gazillion.PartyMemberInfo.CreateBuilder()
                    .SetPlayerDbId(PlayerDbId)
                    .SetPlayerName(PlayerName);

                if (Boosts != null)
                    builder.AddRangeBoosts(Boosts);

                if (ConsoleAccountId != null)
                    builder.SetConsoleAccountId(ConsoleAccountId.Value);

                if (SecondaryConsoleAccountId != null)
                    builder.SetSecondaryConsoleAccountId(SecondaryConsoleAccountId.Value);

                if (SecondaryPlayerName != null)
                    builder.SetSecondaryPlayerName(SecondaryPlayerName);

                return builder.Build();
            }
#else
            public readonly Gazillion.PerPlayerInfo ToProtobuf()
            {
                return Gazillion.PerPlayerInfo.CreateBuilder()
                    .SetPlayerName(PlayerName)
                    .SetPlayerSessionId(PlayerDbId)
                    .SetPlayerDbId(PlayerDbId)
                    .Build();
            }
#endif
        }

        public struct PartyInfo
        {
            public ulong GroupId;                       // required
            public Gazillion.GroupType Type;            // required
            public ulong LeaderDbId;                    // required
            public ulong DifficultyTierProtoId;         // required
            public string GroupPSNSessionId;            // optional
            public List<PartyMemberInfo> Members;       // repeated
            public string VoiceChatFrontendIPAdd;       // optional
            public string VoiceChatFrontendPort;        // optional

            public PartyInfo()
            {
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            public readonly Gazillion.PartyInfo ToProtobuf()
            {
                var builder = Gazillion.PartyInfo.CreateBuilder()
                    .SetGroupId(GroupId)
                    .SetType(Type)
                    .SetLeaderDbId(LeaderDbId)
                    .SetDifficultyTierProtoId(DifficultyTierProtoId);

                if (GroupPSNSessionId != null)
                    builder.SetGroupPSNSessionId(GroupPSNSessionId);

                if (Members != null)
                {
                    foreach (PartyMemberInfo member in Members)
                        builder.AddMembers(member.ToProtobuf());
                }

                if (VoiceChatFrontendIPAdd != null)
                    builder.SetVoiceChatFrontendIPAddr(VoiceChatFrontendIPAdd);

                if (VoiceChatFrontendPort != null)
                    builder.SetVoiceChatFrontendPort(VoiceChatFrontendPort);

                return builder.Build();
            }
#else
            public readonly Gazillion.CurrentPartyInfo ToProtobuf()
            {
                var builder = Gazillion.CurrentPartyInfo.CreateBuilder()
                    .SetGroupId(GroupId)
                    .SetGroupType(Type);

                if (GroupPSNSessionId != null)
                    builder.SetGroupPSNSessionId(GroupPSNSessionId);

                if (Members != null)
                {
                    if (Members.Count == 1)
                    {
                        builder.SetLeader(Members[0].ToProtobuf());
                    }
                    else
                    {
                        foreach (PartyMemberInfo member in Members)
                        {
                            if (member.PlayerDbId == LeaderDbId)
                                builder.SetLeader(member.ToProtobuf());
                            else
                                builder.AddMembers(member.ToProtobuf());
                        }
                    }
                }

                return builder.Build();
            }
#endif
        }
    }
}
