using Gazillion;
using Google.ProtocolBuffers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Network;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Social.Communities;

namespace MHServerEmu.Games.Social.Parties
{
    public class PartyManager
    {
        // NOTE: It seems client-side party management functions are merged with ClientGame.

        private static readonly Logger Logger = LogManager.CreateLogger();

        // This is a local cache of the authoritative data from the PlayerManager. May be out of date.
        private readonly Dictionary<ulong, Party> _localParties = new();

        public Game Game { get; }

        public PartyManager(Game game)
        {
            Game = game;
        }

        public Party GetParty(ulong partyId)
        {
            if (_localParties.TryGetValue(partyId, out Party party) == false)
                return null;

            return party;
        }

        public void OnClientPartyOperationRequest(Player player, in PartyApi.PartyOperationPayload request)
        {
            Party party = player.GetParty();

            switch (request.Operation)
            {
                case PartyApi.GroupingOperationType.eGOP_InvitePlayer:
                    if (player.CanFormParty() == false)
                    {
                        SendOperationResultToClient(player, request, PartyApi.GroupingOperationResult.eGOPR_SystemError);
                        return;
                    }

                    SendOperationRequestToPlayerManager(request);
                    break;

                case PartyApi.GroupingOperationType.eGOP_AcceptInvite:
                case PartyApi.GroupingOperationType.eGOP_DeclineInvite:
                case PartyApi.GroupingOperationType.eGOP_LeaveParty:
                    // No extra validation required here.
                    SendOperationRequestToPlayerManager(request);
                    break;

                case PartyApi.GroupingOperationType.eGOP_DisbandParty:
                case PartyApi.GroupingOperationType.eGOP_KickPlayer:
                case PartyApi.GroupingOperationType.eGOP_ChangeLeader:
                case PartyApi.GroupingOperationType.eGOP_ConvertToRaid:
                case PartyApi.GroupingOperationType.eGOP_ConvertToParty:
                    // Need to be a party leader for these.
                    if (player.IsPartyLeader() == false)
                    {
                        SendOperationResultToClient(player, request, PartyApi.GroupingOperationResult.eGOPR_NotLeader);
                        return;
                    }

                    SendOperationRequestToPlayerManager(request);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ConvertToRaidAccept:
                    if (party != null)
                        player.BeginTeleportToPartyMember(party.LeaderId);
                    break;

                case PartyApi.GroupingOperationType.eGOP_ConvertToRaidDecline:
                    // Boot this ungrateful player from the party for refusing to comply with the benevolent leader's demands.
                    PartyApi.PartyOperationPayload leaveRequest = request;
                    leaveRequest.Operation = PartyApi.GroupingOperationType.eGOP_LeaveParty;
                    SendOperationRequestToPlayerManager(leaveRequest);
                    break;

                default:
                    Verify.IsTrue(false, $"Unhandled operation {request.Operation} from player {player}");
                    SendOperationResultToClient(player, request, PartyApi.GroupingOperationResult.eGOPR_SystemError);
                    break;
            }
        }

        public void OnPartyOperationRequestServerResult(ulong playerDbId, in PartyApi.PartyOperationPayload request, PartyApi.GroupingOperationResult result)
        {
            Player player = Game.EntityManager.GetEntityByDbGuid<Player>(playerDbId);
            if (!Verify.IsNotNull(player)) return;

            switch (request.Operation)
            {
                case PartyApi.GroupingOperationType.eGOP_InvitePlayer:
                    // Automatically decline invites from ignored players.
                    CommunityMember member = player.Community.GetMember(request.RequestingPlayerDbId);
                    if (member != null && member.IsIgnored())
                    {
                        PartyApi.PartyOperationPayload declineRequest = new()
                        {
                            RequestingPlayerDbId = playerDbId,
                            RequestingPlayerName = player.GetName(),
                            Operation = PartyApi.GroupingOperationType.eGOP_DeclineInvite,
                            DifficultyTierProtoId = request.DifficultyTierProtoId,
                        };

                        SendOperationRequestToPlayerManager(declineRequest);
                        return;
                    }
                    break;

                case PartyApi.GroupingOperationType.eGOP_DeclineInvite:
                    // The client interprets decline requests as if they are coming from the target player,
                    // so don't forward this back to the declining player.
                    if (request.RequestingPlayerDbId == player.DatabaseUniqueId)
                        return;
                    break;
            }

            SendOperationResultToClient(player, request, result);
        }

        public void OnPartyInfoServerUpdate(ulong playerDbId, ulong groupId, in PartyApi.PartyInfo? partyInfo)
        {
            if (partyInfo != null)
                CreateOrUpdateParty(partyInfo.Value);

            // Relay update to the player
            Player player = Game.EntityManager.GetEntityByDbGuid<Player>(playerDbId);
            if (player != null)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                var clientUpdate = PartyInfoClientUpdate.CreateBuilder()
                    .SetGroupId(groupId);

                if (partyInfo is PartyApi.PartyInfo partyInfoValue)
                    clientUpdate.SetPartyInfo(partyInfoValue.ToProtobuf());

                player.SendMessage(clientUpdate.Build());
#else
                // V48_NOTE: 1.48 also has ClientCreateGroup, which we currently don't use.
                if (partyInfo is PartyApi.PartyInfo partyInfoValue && partyInfoValue.Members != null)
                    player.PlayerConnection.SendGroupingMessage(partyInfoValue.ToProtobuf());
#endif
            }
        }

#if GAME_VERSION_1_48
        public void OnRoutedGroupingMessage(ulong playerDbId, IMessage message)
        {
            Player player = Game.EntityManager.GetEntityByDbGuid<Player>(playerDbId);
            player?.PlayerConnection.SendGroupingMessage(message);
        }
#endif

        public void OnPartyMemberInfoServerUpdate(ulong playerDbId, ulong groupId, PartyApi.PartyMemberEvent memberEvent, in PartyApi.PartyMemberInfo memberInfo)
        {
            // Update local party
            Party party = GetParty(groupId);
            if (party != null)
            {
                switch (memberEvent)
                {
                    case PartyApi.PartyMemberEvent.ePME_Add:
                        party.AddMember(memberInfo);
                        break;

                    case PartyApi.PartyMemberEvent.ePME_Remove:
                        party.RemoveMember(memberInfo.PlayerDbId, GroupLeaveReason.GROUP_LEAVE_REASON_LEFT);
                        break;

                    case PartyApi.PartyMemberEvent.ePME_Update:
                        party.UpdateMember(memberInfo);
                        break;
                }

                TryCleanUpParty(groupId);
            }

            // Relay update to the player
            Player player = Game.EntityManager.GetEntityByDbGuid<Player>(playerDbId);
            if (player != null)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_52
                var clientUpdate = PartyMemberInfoClientUpdate.CreateBuilder()
                    .SetGroupId(groupId)
                    .SetMemberDbGuid(memberInfo.PlayerDbId)
                    .SetMemberEvent((Gazillion.PartyMemberEvent)memberEvent);

                if (memberEvent != PartyApi.PartyMemberEvent.ePME_Remove)
                    clientUpdate.SetMemberInfo(memberInfo.ToProtobuf());

                player.SendMessage(clientUpdate.Build());
#else
                IMessage clientUpdate = null;

                switch (memberEvent)
                {
                    case PartyApi.PartyMemberEvent.ePME_Add:
                        clientUpdate = PlayerJoinedGroup.CreateBuilder()
                            .SetJoiningPlayerName(memberInfo.PlayerName)
                            .SetPlayerSessionId(memberInfo.PlayerDbId)
                            .SetGroupId(groupId)
                            .Build();
                        break;

                    case PartyApi.PartyMemberEvent.ePME_Remove:
                        if (memberInfo.PlayerDbId == playerDbId)
                        {
                            clientUpdate = ClientBootedFromGroup.CreateBuilder()
                                .SetGroupId(groupId)
                                .SetLeaveReason(GroupLeaveReason.GROUP_LEAVE_REASON_LEFT)
                                .Build();
                        }
                        else
                        {
                            clientUpdate = PlayerLeftGroup.CreateBuilder()
                                .SetLeaverName(memberInfo.PlayerName)
                                .SetPlayerSessionId(memberInfo.PlayerDbId)
                                .SetGroupId(groupId)
                                .SetLeaveReason(GroupLeaveReason.GROUP_LEAVE_REASON_LEFT)
                                .Build();
                        }
                        break;

                    // Update is used only to update party boost conditions,
                    // which don't appear to be replicated to clients in pre-BUE.
                }

                if (clientUpdate != null)
                    player.PlayerConnection.SendGroupingMessage(clientUpdate);
#endif
            }
        }

        public void OnPlayerEnteredRegion(Player player)
        {
            foreach (Party party in _localParties.Values)
            {
                if (party.IsMember(player))
                {
                    player.RefreshPartyOnRegionEnter(party);
                    return;
                }
            }
        }

        public void OnPlayerDestroyed(Player player)
        {
            ulong partyId = player.PartyId;
            if (partyId != 0)
                TryCleanUpParty(partyId);
        }

        private Party CreateOrUpdateParty(in PartyApi.PartyInfo partyInfo)
        {
            ulong partyId = partyInfo.GroupId;

            if (_localParties.TryGetValue(partyId, out Party localParty) == false)
            {
                localParty = new(partyId);
                _localParties.Add(partyId, localParty);
                Logger.Info($"Added party 0x{partyId:X} to game 0x{Game.Id:X}");
            }

            localParty.SetFromMessage(partyInfo);

            return localParty;
        }

        private void TryCleanUpParty(ulong partyId)
        {
            if (_localParties.TryGetValue(partyId, out Party party) == false)
                return;

            // Do not remove if any of the players is still in this game instance.
            EntityManager entityManager = Game.EntityManager;
            foreach (var kvp in party)
            {
                ulong playerDbId = kvp.Value.PlayerDbId;
                Player player = entityManager.GetEntityByDbGuid<Player>(playerDbId);
                if (player != null)
                    return;
            }

            _localParties.Remove(partyId);

            Logger.Info($"Removed party 0x{partyId:X} from game 0x{Game.Id:X}");
        }

        private static void SendOperationRequestToPlayerManager(in PartyApi.PartyOperationPayload request)
        {
            ServiceMessage.PartyOperationRequest message = new(request);
            ServerManager.Instance.SendMessageToService(GameServiceType.PlayerManager, message);
        }

        private static void SendOperationResultToClient(Player player, in PartyApi.PartyOperationPayload request, PartyApi.GroupingOperationResult result)
        {
            if (!Verify.IsNotNull(player)) return;

#if GAME_VERSION_1_52 || GAME_VERSION_1_52
            PartyOperationRequestClientResult message = PartyOperationRequestClientResult.CreateBuilder()
                .SetRequest(request.ToProtobuf())
                .SetResult((Gazillion.GroupingOperationResult)result)
                .Build();

            player.SendMessage(message);
#else
            IMessage message = BuildResultMessage(player, request, result);
            if (message != null)
                player.PlayerConnection.SendGroupingMessage(message);
#endif
        }

#if GAME_VERSION_1_48
        private static GroupingOperationResult GetGazillionGroupingOperationResult(PartyApi.GroupingOperationResult result)
        {
            return result switch
            {
                PartyApi.GroupingOperationResult.eGOPR_Success                  => GroupingOperationResult.eGOPR_Success,
                PartyApi.GroupingOperationResult.eGOPR_SystemError              => GroupingOperationResult.eGOPR_SystemError,
                PartyApi.GroupingOperationResult.eGOPR_TargetPlayerNotFound     => GroupingOperationResult.eGOPR_TargetPlayerNotFound,
                PartyApi.GroupingOperationResult.eGOPR_TargetedSelf             => GroupingOperationResult.eGOPR_TargetedSelf,
                PartyApi.GroupingOperationResult.eGOPR_AlreadyHasInvite         => GroupingOperationResult.eGOPR_AlreadyHasInvite,
                PartyApi.GroupingOperationResult.eGOPR_PartyFull                => GroupingOperationResult.eGOPR_PartyFull,
                PartyApi.GroupingOperationResult.eGOPR_NotLeader                => GroupingOperationResult.eGOPR_NotLeader,
                PartyApi.GroupingOperationResult.eGOPR_PendingPartyDisbanded    => GroupingOperationResult.eGOPR_PendingPartyDisbanded,
                PartyApi.GroupingOperationResult.eGOPR_AlreadyInParty           => GroupingOperationResult.eGOPR_AlreadyInParty,
                // 1.48 values without equivalents: eGOPR_AutoParyPreventsKick, eGOPR_PartyPortalLeadsToMatch
                _                                                               => GroupingOperationResult.eGOPR_SystemError,
            };
        }
#endif

#if GAME_VERSION_1_48
        private static IMessage BuildResultMessage(Player player, in PartyApi.PartyOperationPayload request, PartyApi.GroupingOperationResult result)
        {
            switch (request.Operation)
            {
                case PartyApi.GroupingOperationType.eGOP_InvitePlayer:
                    if (player.DatabaseUniqueId == request.TargetPlayerDbId)
                    {
                        return ClientInvitedToGroup.CreateBuilder()
                            .SetInvitingPlayerName(request.RequestingPlayerName)
                            .SetGroupId(0)
                            .SetUsePortal(false)
                            .SetHasTemporaryRegions(false)
                            .Build();
                    }
                    break;

                case PartyApi.GroupingOperationType.eGOP_AcceptInvite:
                    if (player.DatabaseUniqueId == request.RequestingPlayerDbId)
                        return ClientInviteAcceptFailed.DefaultInstance;
                    break;

                case PartyApi.GroupingOperationType.eGOP_DeclineInvite:
                    return PlayerDeclinedInvite.CreateBuilder()
                        .SetDeclinerName(request.RequestingPlayerName)
                        .SetDeclinerSessionId(request.RequestingPlayerDbId)
                        .Build();

                case PartyApi.GroupingOperationType.eGOP_KickPlayer:
                    if (result != PartyApi.GroupingOperationResult.eGOPR_Success)
                    {
                        return KickGroupMemberAttemptFailed.CreateBuilder()
                            .SetReason(GetGazillionGroupingOperationResult(result))
                            .Build();
                    }
                    break;
            }

            return null;
        }
#endif
    }
}
