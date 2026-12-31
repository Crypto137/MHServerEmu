namespace MHServerEmu.Core.Network
{
    /// <summary>
    /// Provides an implementation of BUE-like party API that is compatible with pre-BUE versions of the game.
    /// </summary>
    public static class PartyApi
    {
        // GroupingOperationType and GroupingOperationResult values need to match the 1.52/1.53 protocol exactly because we cast them for conversion. 

        public enum GroupingOperationType
        {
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

    }
}
