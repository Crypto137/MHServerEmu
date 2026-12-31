using Gazillion;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.Network;
using MHServerEmu.Games.GameData;
using MHServerEmu.PlayerManagement.Players;

namespace MHServerEmu.PlayerManagement.Social
{
    /// <summary>
    /// The authority on all parties across all game instances on the server.
    /// </summary>
    public class MasterPartyManager
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        private readonly Dictionary<ulong, MasterParty> _parties = new();

        private readonly PlayerManagerService _playerManager;

        private ulong _currentPartyId = 0;

        public MasterPartyManager(PlayerManagerService playerManager)
        {
            _playerManager = playerManager;
        }

        public void OnPlayerRegionTransferFinished(PlayerHandle player)
        {
            // V48_FIXME
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            // The client "loses" pending party invites on region change, so just cancel it here as well.
            // This won't do anything if there isn't an actual pending invite.
            CancelPartyInvite(player);

            // Sync party info
            if (player.CurrentParty != null)
            {
                player.CurrentParty.SyncPartyInfo(player);
            }
            else
            {
                // No party (we are assuming CurrentGame is not null because this is a callback for a transfer confirmation)
                ServiceMessage.PartyInfoServerUpdate message = new(player.CurrentGame.Id, player.PlayerDbId, 0, null);
                ServerManager.Instance.SendMessageToService(GameServiceType.GameInstance, message);
            }
#endif
        }

        public void OnPlayerRemoved(PlayerHandle player)
        {
            CancelPartyInvite(player);
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            RemoveMemberFromParty(player, GroupLeaveReason.GROUP_LEAVE_REASON_DISCONNECTED);
#else
            RemoveMemberFromParty(player, GroupLeaveReason.GROUP_LEAVE_REASON_LEFT);
#endif
        }

        // V48_FIXME
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public PartyApi.GroupingOperationResult DoPartyOperation(ref PartyApi.PartyOperationPayload request, HashSet<PlayerHandle> playersToNotify)
        {
            PartyApi.GroupingOperationResult result = PartyApi.GroupingOperationResult.eGOPR_SystemError;

            // Get requesting player
            ulong requestingPlayerDbId = request.RequestingPlayerDbId;
            PlayerHandle requestingPlayer = _playerManager.ClientManager.GetPlayer(requestingPlayerDbId);
            if (!Verify.IsNotNull(requestingPlayer, $"Player 0x{requestingPlayerDbId:X} not found"))
                return result;

            playersToNotify.Add(requestingPlayer);

            // Get target player (may not be online, in which case it's going to be null here)
            PlayerHandle targetPlayer;
            if (request.TargetPlayerDbId != null)
            {
                ulong targetPlayerId = request.TargetPlayerDbId.Value;
                targetPlayer = _playerManager.ClientManager.GetPlayer(targetPlayerId);
            }
            else
            {
                targetPlayer = _playerManager.ClientManager.GetPlayer(request.TargetPlayerName);
                if (targetPlayer != null)
                {
                    request.TargetPlayerDbId = targetPlayer.PlayerDbId;
                    request.TargetPlayerName = targetPlayer.PlayerName;
                }
            }

            PrototypeId difficultyTierProtoRef = request.DifficultyTierProtoId != null ? (PrototypeId)request.DifficultyTierProtoId.Value : 0;

            switch (request.Operation)
            {
                case PartyApi.GroupingOperationType.eGOP_InvitePlayer:
                    result = DoPartyOperationInvitePlayer(requestingPlayer, targetPlayer);
                    if (result == PartyApi.GroupingOperationResult.eGOPR_Success)
                        playersToNotify.Add(targetPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_AcceptInvite:
                    requestingPlayer.PendingParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationAcceptInvite(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_DeclineInvite:
                    requestingPlayer.PendingParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationDeclineInvite(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_LeaveParty:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationLeaveParty(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_DisbandParty:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationDisbandParty(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_KickPlayer:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationKickPlayer(requestingPlayer, targetPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ChangeLeader:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationChangeLeader(requestingPlayer, targetPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ConvertToRaid:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationConvertToRaid(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ConvertToParty:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationConvertToParty(requestingPlayer);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ChangeDifficulty:
                    requestingPlayer.CurrentParty?.GetMembers(playersToNotify);
                    result = DoPartyOperationChangeDifficulty(requestingPlayer, difficultyTierProtoRef);
                    break;

                default:
                    Verify.IsTrue(false, $"Unhandled party operation {request.Operation}");
                    break;
            }

            return result;
        }
#endif

        #region Operations

        private PartyApi.GroupingOperationResult DoPartyOperationInvitePlayer(PlayerHandle requestingPlayer, PlayerHandle targetPlayer)
        {
            if (requestingPlayer == null)
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            if (targetPlayer == null)
                return PartyApi.GroupingOperationResult.eGOPR_TargetPlayerNotFound;

            if (targetPlayer == requestingPlayer)
                return PartyApi.GroupingOperationResult.eGOPR_TargetedSelf;

            if (targetPlayer.HasVisitedTown == false)
                return PartyApi.GroupingOperationResult.eGOPR_HasNoCheckpoint;

            if (targetPlayer.CurrentParty != null)
            {
                if (requestingPlayer.CurrentParty != null && requestingPlayer.CurrentParty == targetPlayer.CurrentParty)
                    return PartyApi.GroupingOperationResult.eGOPR_NoChange;

                return PartyApi.GroupingOperationResult.eGOPR_AlreadyInParty;
            }

            if (targetPlayer.PendingParty != null)
                return PartyApi.GroupingOperationResult.eGOPR_AlreadyHasInvite;

            MasterParty party = requestingPlayer.CurrentParty;
            if (party == null)
            {
                // The requesting player will be the leader of the new party by default.
                party = CreateParty(requestingPlayer);
            }
            else
            {
                if (requestingPlayer != party.Leader)
                    return PartyApi.GroupingOperationResult.eGOPR_NotLeader;
            }

            if (party.IsFull())
                return PartyApi.GroupingOperationResult.eGOPR_PartyFull;

            party.AddInvite(targetPlayer);

            Logger.Trace($"DoPartyOperationInvitePlayer(): Success for [{requestingPlayer}] => [{targetPlayer}]");

            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationAcceptInvite(PlayerHandle player)
        {
            if (player == null)
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            if (player.PendingParty == null)
                return PartyApi.GroupingOperationResult.eGOPR_PendingPartyDisbanded;

            if (player.CurrentParty != null)
                return PartyApi.GroupingOperationResult.eGOPR_AlreadyInParty;

            MasterParty party = player.PendingParty;
            if (party.HasInvite(player) == false)
            {
                player.PendingParty = null;
                return PartyApi.GroupingOperationResult.eGOPR_NoPendingInvite;
            }

            if (party.IsFull())
                return PartyApi.GroupingOperationResult.eGOPR_PartyFull;

            party.AddMember(player);
            
            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationDeclineInvite(PlayerHandle player)
        {
            if (player == null)
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            if (player.PendingParty == null)
                return PartyApi.GroupingOperationResult.eGOPR_PendingPartyDisbanded;

            MasterParty party = player.PendingParty;
            if (party.HasInvite(player) == false)
                return PartyApi.GroupingOperationResult.eGOPR_NoPendingInvite;

            CancelPartyInvite(player);

            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationLeaveParty(PlayerHandle player)
        {
            if (player == null)
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            MasterParty party = player.CurrentParty;
            if (party == null)
                return PartyApi.GroupingOperationResult.eGOPR_NotInParty;

            RemoveMemberFromParty(player, GroupLeaveReason.GROUP_LEAVE_REASON_LEFT);
            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationDisbandParty(PlayerHandle player)
        {
            PartyApi.GroupingOperationResult result = ValidatePartyLeader(player);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            DisbandParty(player.CurrentParty);
            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationKickPlayer(PlayerHandle requestingPlayer, PlayerHandle targetPlayer)
        {
            if (targetPlayer == null)
                return PartyApi.GroupingOperationResult.eGOPR_TargetPlayerNotFound;

            PartyApi.GroupingOperationResult result = ValidatePartyLeader(requestingPlayer);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            RemoveMemberFromParty(targetPlayer, GroupLeaveReason.GROUP_LEAVE_REASON_BOOTED);
            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationChangeLeader(PlayerHandle requestingPlayer, PlayerHandle targetPlayer)
        {
            if (targetPlayer == null)
                return PartyApi.GroupingOperationResult.eGOPR_TargetPlayerNotFound;

            PartyApi.GroupingOperationResult result = ValidatePartyLeader(requestingPlayer);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            requestingPlayer.CurrentParty.SetLeader(targetPlayer);
            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

        private PartyApi.GroupingOperationResult DoPartyOperationConvertToRaid(PlayerHandle player)
        {
            PartyApi.GroupingOperationResult result = ValidatePartyLeader(player);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            MasterParty party = player.CurrentParty;

            if (party.SetType(GroupType.GroupType_Raid) == false)
                return PartyApi.GroupingOperationResult.eGOPR_NoChange;

            foreach (PlayerHandle member in party)
                member.CheckWorldViewRegionAvailability();

            return PartyApi.GroupingOperationResult.eGOPR_Success;           
        }

        private PartyApi.GroupingOperationResult DoPartyOperationConvertToParty(PlayerHandle player)
        {
            PartyApi.GroupingOperationResult result = ValidatePartyLeader(player);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            MasterParty party = player.CurrentParty;

            if (party.MemberCount > GameDatabase.GlobalsPrototype.PlayerPartyMaxSize)
                return PartyApi.GroupingOperationResult.eGOPR_PartyFull;

            if (party.SetType(GroupType.GroupType_Party) == false)
                return PartyApi.GroupingOperationResult.eGOPR_NoChange;

            foreach (PlayerHandle member in party)
                member.CheckWorldViewRegionAvailability();

            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private PartyApi.GroupingOperationResult DoPartyOperationChangeDifficulty(PlayerHandle player, PrototypeId difficultyTierProtoRef)
        {
            PartyApi.GroupingOperationResult result = ValidatePartyLeader(player);
            if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                return result;

            if (!Verify.IsTrue(difficultyTierProtoRef != PrototypeId.Invalid))
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            // CurrentParty is null checked in ValidatePartyLeader()
            if (player.CurrentParty.SetDifficultyTier(difficultyTierProtoRef) == false)
                return PartyApi.GroupingOperationResult.eGOPR_NoChange;

            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }
#endif

        #endregion

        #region Party Management

        private MasterParty CreateParty(PlayerHandle player)
        {
            if (!Verify.IsNotNull(player)) return null;
            if (!Verify.IsTrue(player.CurrentParty == null)) return null;

            MasterParty party = new(++_currentPartyId, player);
            _parties.Add(party.Id, party);

            Logger.Trace($"CreateParty(): party=[{party}]");

            return party;
        }

        private bool DisbandParty(MasterParty party)
        {
            if (!Verify.IsNotNull(party)) return false;

            // Clean up remaining members
            using var membersHandle = HashSetPool<PlayerHandle>.Get(out HashSet<PlayerHandle> members);
            party.GetMembers(members);

            foreach (PlayerHandle member in members)
                party.RemoveMember(member, GroupLeaveReason.GROUP_LEAVE_REASON_DISBANDED);

            if (Verify.IsTrue(party.MemberCount == 0, $"Failed to remove all players from party {party}"))
            {
                // Clear world view and cancel reservations
                party.WorldView.Clear();

                // Cancel invitations
                party.CancelAllInvites();

                // Remove from the manager
                _parties.Remove(party.Id);

                Logger.Trace($"DisbandParty(): party=[{party}]");
            }

            foreach (PlayerHandle member in members)
                member.CheckWorldViewRegionAvailability();

            return true;
        }

        private void CancelPartyInvite(PlayerHandle player)
        {
            MasterParty pendingParty = player.PendingParty;
            if (pendingParty == null)
                return;

            pendingParty.RemoveInvite(player);

            if (pendingParty.HasEnoughMembersOrInvitations == false)
                DisbandParty(pendingParty);
        }

        private void RemoveMemberFromParty(PlayerHandle player, GroupLeaveReason reason)
        {
            MasterParty party = player.CurrentParty;
            if (party == null)
                return;

            party.RemoveMember(player, reason);
            player.CheckWorldViewRegionAvailability();

            // If the leader is the only one remaining in the party and there are no pending invites, it's time to disband.
            if (party.HasEnoughMembersOrInvitations == false)
            {
                DisbandParty(party);
                return;
            }

            // Monarchy time: pass leadership to the next in line.
            if (player == party.Leader)
            {
                PlayerHandle nextLeader = party.GetNextLeader();
                party.SetLeader(nextLeader);
            }

            foreach (PlayerHandle member in party)
                member.CheckWorldViewRegionAvailability();
        }

        #endregion

        private static PartyApi.GroupingOperationResult ValidatePartyLeader(PlayerHandle player)
        {
            if (player == null)
                return PartyApi.GroupingOperationResult.eGOPR_SystemError;

            if (player.CurrentParty == null)
                return PartyApi.GroupingOperationResult.eGOPR_NotInParty;

            if (player.CurrentParty.Leader != player)
                return PartyApi.GroupingOperationResult.eGOPR_NotLeader;

            return PartyApi.GroupingOperationResult.eGOPR_Success;
        }
    }
}
