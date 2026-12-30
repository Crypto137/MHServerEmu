using System.Runtime.CompilerServices;
using System.Text;
using Gazillion;
using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.Network;
using MHServerEmu.Core.Serialization;
using MHServerEmu.Core.System.Random;
using MHServerEmu.Core.System.Time;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Common;
using MHServerEmu.Games.Dialog;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.Entities.PowerCollections;
using MHServerEmu.Games.Events;
using MHServerEmu.Games.Events.Templates;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Calligraphy;
using MHServerEmu.Games.GameData.LiveTuning;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.GameData.Tables;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.MetaGames;
using MHServerEmu.Games.Missions;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Powers;
using MHServerEmu.Games.Powers.Conditions;
using MHServerEmu.Games.Properties;
using MHServerEmu.Games.Properties.Evals;
using MHServerEmu.Games.Regions;
using MHServerEmu.Games.Social.Guilds;
using MHServerEmu.Games.Social.Parties;

namespace MHServerEmu.Games.Entities.Avatars
{
    public partial class Avatar : Agent
    {
        private const int MaxNumTransientAbilityKeyMappings = 1;
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private const uint TalentGroupIndexInvalid = 0;
#else
        private const int NumAbilityKeyMappings = 3;
        private const int SlottableTransformKeyMappingIndex = 2;
#endif

        private static readonly Logger Logger = LogManager.CreateLogger();
        private static readonly TimeSpan StandardContinuousPowerRecheckDelay = TimeSpan.FromMilliseconds(150);

        private readonly EventPointer<ActivateSwapInPowerEvent> _activateSwapInPowerEvent = new();
        private readonly EventPointer<RecheckContinuousPowerEvent> _recheckContinuousPowerEvent = new();
        private readonly EventPointer<DelayedPowerActivationEvent> _delayedPowerActivationEvent = new();
        private readonly EventPointer<AvatarEnteredRegionEvent> _avatarEnteredRegionEvent = new();
        private readonly EventPointer<RefreshStatsPowersEvent> _refreshStatsPowerEvent = new();
        private readonly EventPointer<DismissTeamUpAgentEvent> _dismissTeamUpAgentEvent = new();
        private readonly EventPointer<DespawnControlledEvent> _despawnControlledEvent = new();
        private readonly EventPointer<TransformModeChangeEvent> _transformModeChangeEvent = new();
        private readonly EventPointer<TransformModeExitPowerEvent> _transformModeExitPowerEvent = new();
        private readonly EventPointer<UnassignMappedPowersForRespecEvent> _unassignMappedPowersForRespec = new();
        private readonly EventPointer<BodyslideTeleportToTownEvent> _bodyslideTeleportToTownEvent = new();
        private readonly EventPointer<BodyslideTeleportFromTownEvent> _bodyslideTeleportFromTownEvent = new();
        private readonly EventPointer<PowerTeleportEvent> _powerTeleportEvent = new();
        private readonly EventPointer<DeathDialogEvent> _deathDialogEvent = new();

        private InlineArray2<EventPointer<EnableEnduranceRegenEvent>> _enableEnduranceRegenEvents;
        private InlineArray2<EventPointer<UpdateEnduranceEvent>> _updateEnduranceEvents;

        private RepVar_string _playerName = new();
        private ulong _ownerPlayerDbId;

        private List<AbilityKeyMapping> _abilityKeyMappings = new();    // Persistent ability key mappings for each spec
        private List<AbilityKeyMapping> _transientAbilityKeyMappings;   // Non-persistent ability key mappings used for transform modes (init on demand)
        private AbilityKeyMapping _currentAbilityKeyMapping;            // Reference to the currently active ability key mapping

#if GAME_VERSION_1_48
        private int _currentAbilityKeyMappingIndex = 0;
        private int _preTransformAbilityKeyMappingIndex = 0;    // V48_TODO: Find where this is set
#endif

        private ulong _guildId = GuildManager.InvalidGuildId;
        private string _guildName = string.Empty;
        private GuildMembership _guildMembership = GuildMembership.eGMNone;

        private readonly PendingPowerData _continuousPowerData = new();
        private readonly PendingAction _pendingAction = new();

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private PrototypeId _travelPowerOverrideProtoRef = PrototypeId.Invalid;
#endif

        private ulong _avatarSynergyConditionId = ConditionCollection.InvalidConditionId;

#if !GAME_VERSION_1_53
        private ulong _ultimatePrestigeLevel = 0;
#endif

#if GAME_VERSION_1_53
        private Dictionary<PrototypeId, EquipmentSet> _equipmentSets;
#endif

        public uint AvatarWorldInstanceId { get; private set; } = 0;
        public string PlayerName { get => _playerName.Get(); }
        public ulong OwnerPlayerDbId { get => _ownerPlayerDbId; }
        public Agent CurrentTeamUpAgent { get => GetTeamUpAgent(Properties[PropertyEnum.AvatarTeamUpAgent]); }
        public Agent CurrentVanityPet { get => GetCurrentVanityPet(); }

        public AvatarPrototype AvatarPrototype { get => Prototype as AvatarPrototype; }
        public int PrestigeLevel { get => Properties[PropertyEnum.AvatarPrestigeLevel]; }
#if GAME_VERSION_1_53
        public int OmegaPrestigeLevel { get => Properties[PropertyEnum.AvatarOmegaPrestigeLevel]; }
#endif
        public override bool IsAtLevelCap { get => CharacterLevel >= GetAvatarLevelCap(); }
        public override int Throwability { get => GetThrowability(); }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public PrototypeId EquippedCostumeRef { get => Properties[PropertyEnum.CostumeCurrent]; }
#else
        public PrototypeId EquippedCostumeRef { get => GetEquippedCostume() is Item equippedCostume ? equippedCostume.PrototypeDataRef : PrototypeId.Invalid; }
#endif

        public bool IsUsingGamepadInput { get; set; } = false;
        public PrototypeId CurrentTransformMode { get; private set; } = PrototypeId.Invalid;

        public override bool IsMovementAuthoritative => false;
        public override bool CanBeRepulsed => false;
        public override bool CanRepulseOthers => false;

        public bool IsContinuouslyAttacking { get => _continuousPowerData.PowerProtoRef != PrototypeId.Invalid; }
        public PrototypeId ContinuousPowerDataRef { get => _continuousPowerData.PowerProtoRef; }
        public ulong ContinuousAttackTarget { get => _continuousPowerData.TargetId; }

        public Power PendingPower { get => GetPower(_pendingAction.PowerProtoRef); }
        public PrototypeId PendingPowerDataRef { get => _pendingAction.PowerProtoRef; }
        public PendingActionState PendingActionState { get => _pendingAction.PendingActionState; }

        public PrototypeId TeamUpPowerRef { get => GameDatabase.GlobalsPrototype.TeamUpSummonPower; }
        public PrototypeId UltimatePowerRef { get => AvatarPrototype.UltimatePowerRef; }

        public AvatarModePrototype AvatarModePrototype { get => GameDatabase.GetPrototype<AvatarModePrototype>(Properties[PropertyEnum.AvatarMode]); }
        public AvatarMode AvatarMode { get => AvatarModePrototype?.AvatarModeEnum ?? AvatarMode.Invalid; }
        public PrototypeGuid PrototypeGuid { get => GameDatabase.GetPrototypeGuid(PrototypeDataRef); }
        public Inventory ControlledInventory { get => GetInventory(InventoryConvenienceLabel.Controlled); }
        public Agent ControlledAgent { get => GetControlledAgent(); }

#if !GAME_VERSION_1_53
        public ulong UltimatePrestigeLevel { get => _ultimatePrestigeLevel; }
#endif

        public Avatar(Game game) : base(game) { }

        public override string ToString()
        {
            return $"{base.ToString()}, Player={_playerName?.Get()} (0x{_ownerPlayerDbId:X})";
        }

        public override bool Initialize(EntitySettings settings)
        {
            base.Initialize(settings);

            // NOTE: We need to set owner player dbid asap for it to be restored in persistent conditions
            Player player = Game.EntityManager.GetEntity<Player>(settings.InventoryLocation.ContainerId);
            if (player != null)
                _ownerPlayerDbId = player.DatabaseUniqueId;

            return true;
        }

        public override bool ApplyInitialReplicationState(ref EntitySettings settings)
        {
            if (base.ApplyInitialReplicationState(ref settings) == false)
                return false;

            Player player = Game.EntityManager.GetEntity<Player>(settings.InventoryLocation.ContainerId);
            if (Verify.IsNotNull(player))
            {
                SetPlayer(player);
                SetGuildMembership(player.GuildId, player.GuildName, player.GuildMembership);
            }

            if (settings.ArchiveData != null)
            {
                if (player != null)
                {
                    TryLevelUp(player, true);
                    RestoreMissionRewardProperties(player);
                }

                ResetResources(false);
            }

            // Resurrect if dead
            if (IsDead)
                Resurrect();

            // Restore level state by running the level up code
            int level = CharacterLevel;
            OnLevelUp(level, level, false);

            return true;
        }

        protected override void BindReplicatedFields()
        {
            base.BindReplicatedFields();

            _playerName.Bind(this, AOINetworkPolicyValues.AOIChannelProximity | AOINetworkPolicyValues.AOIChannelParty | AOINetworkPolicyValues.AOIChannelOwner);
        }

        protected override void UnbindReplicatedFields()
        {
            base.UnbindReplicatedFields();

            _playerName.Unbind();
        }

        public override bool Serialize(Archive archive)
        {
            bool success = base.Serialize(archive);

            if (archive.IsTransient)
            {
                success &= Serializer.Transfer(archive, ref _playerName);
                success &= Serializer.Transfer(archive, ref _ownerPlayerDbId);

                // There is an unused string here that is always empty
                string emptyString = string.Empty;
                success &= Serializer.Transfer(archive, ref emptyString);
                Verify.IsTrue(emptyString == string.Empty);

                if (archive.IsReplication)
                    success &= GuildMember.SerializeReplicationRuntimeInfo(archive, ref _guildId, ref _guildName, ref _guildMembership);
            }

            success &= Serializer.Transfer(archive, ref _abilityKeyMappings);

#if GAME_VERSION_1_48
            // V48_NOTE: The client clamps these to the 0-2 range.
            success &= Serializer.Transfer(archive, ref _currentAbilityKeyMappingIndex);
            success &= Serializer.Transfer(archive, ref _preTransformAbilityKeyMappingIndex);
#endif

            // Custom data
            if (archive.IsPersistent)
            {
#if !GAME_VERSION_1_53
                success &= Serializer.Transfer(archive, ref _ultimatePrestigeLevel);
#endif
            }

            return success;
        }

        public override void OnUnpackComplete(Archive archive)
        {
            base.OnUnpackComplete(archive);

            // Restore persistent cooldowns
            if (archive.IsPersistent)
            {
                using var setDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> setDict);

                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.PowerCooldownDurationPersistent))
                {
                    Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                    PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
                    if (!Verify.IsNotNull(powerProto))
                        continue;

                    // Discard if no longer flagged as persistent
                    if (Power.IsCooldownPersistent(powerProto) == false)
                        continue;

                    setDict[new(PropertyEnum.PowerCooldownDuration, powerProtoRef)] = kvp.Value;
                }

                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.PowerCooldownStartTimePersistent))
                {
                    Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                    PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
                    if (!Verify.IsNotNull(powerProto))
                        continue;

                    // Discard if no longer flagged as persistent
                    if (Power.IsCooldownPersistent(powerProto) == false)
                        continue;

                    setDict[new(PropertyEnum.PowerCooldownStartTime, powerProtoRef)] = kvp.Value;
                }

                foreach (var kvp in setDict)
                    Properties[kvp.Key] = kvp.Value;
            }
        }

        public void SetPlayer(Player player)
        {
            _playerName.Set(player.GetName());
            _ownerPlayerDbId = player.DatabaseUniqueId;

#if GAME_VERSION_1_48
            // Avatars don't have a player in ApplyInitialReplicationState() to get unlocked spec index from,
            // so we need to do it here too. There is probably a more appropriate way to handle this.
            UpdatePowerPointsUnspent();
#endif
        }

        public void SetTutorialProps(HUDTutorialPrototype hudTutorialProto)
        {
            if (hudTutorialProto.AllowMovement == false)
                Properties[PropertyEnum.TutorialImmobilized] = true;
            if (hudTutorialProto.AllowPowerUsage == false)
                Properties[PropertyEnum.TutorialPowerLock] = true;
            if (hudTutorialProto.AllowTakingDamage == false)
                Properties[PropertyEnum.TutorialInvulnerable] = true;
        }

        public void ResetTutorialProps()
        {
            Properties.RemoveProperty(PropertyEnum.TutorialImmobilized);
            Properties.RemoveProperty(PropertyEnum.TutorialPowerLock);
            Properties.RemoveProperty(PropertyEnum.TutorialInvulnerable);
        }

        public bool SelectVanityTitle(PrototypeId vanityTitleProtoRef)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            if (player.IsVanityTitleUnlocked(vanityTitleProtoRef) == false)
                return false;

            Properties[PropertyEnum.AvatarVanityTitle] = vanityTitleProtoRef;
            return true;
        }

        #region World and Positioning

        public override SimulateResult SetSimulated(bool simulated)
        {
            SimulateResult result = base.SetSimulated(simulated);

            if (result == SimulateResult.Set)
            {
                // TODO: Add a helper function for applying mods? (pvp / infinity / omega)

                // Apply PvP upgrade bonuses
                using var pvpUpgradeListHandle = ListPool<(PrototypeId, int)>.Get(out List<(PrototypeId, int)> pvpUpgradeList);

                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.PvPUpgrades))
                {
                    Property.FromParam(kvp.Key, 0, out PrototypeId pvpUpgradeProtoRef);
                    int rank = kvp.Value;
                    pvpUpgradeList.Add((pvpUpgradeProtoRef, rank));
                }

                foreach (var pvpUpgrade in pvpUpgradeList)
                    ModChangeModEffects(pvpUpgrade.Item1, pvpUpgrade.Item2);

                // Apply alternate advancement (infinity / omega) bonuses
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                if (Game.InfinitySystemEnabled)
                {
                    ApplyInfinityBonuses();
                }
                else
#endif
                {
#if !GAME_VERSION_1_53
                    ApplyOmegaBonuses();
#endif
                }
            }

            return result;
        }

        public override bool CanMove()
        {
            if (base.CanMove() == false)
                return IsInPendingActionState(PendingActionState.FindingLandingSpot);

            return PendingActionState != PendingActionState.VariableActivation && PendingActionState != PendingActionState.AvatarSwitchInProgress;
        }

        public override ChangePositionResult ChangeRegionPosition(Vector3? position, Orientation? orientation, ChangePositionFlags flags = ChangePositionFlags.None)
        {
            if (!Verify.IsTrue(position != null || orientation != null)) return ChangePositionResult.NotChanged;

            // Orientation only changes skip AOI processing
            if (position == null)
                return base.ChangeRegionPosition(position, orientation, flags);

            // Get player for AOI update
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return ChangePositionResult.NotChanged;

            ChangePositionResult result;

            if (player.AOI.ContainsPosition(position.Value))
            {
                if (flags.HasFlag(ChangePositionFlags.Teleport))
                    DespawnPersistentAgents();

                // Do a normal position change and update AOI if the position is loaded
                result = base.ChangeRegionPosition(position, orientation, flags);
                if (result == ChangePositionResult.PositionChanged)
                {
                    // Increment AvatarWorldInstanceId before updating AOI to make sure it reaches clients.
                    if (flags.HasFlag(ChangePositionFlags.EnterWorld))
                        AvatarWorldInstanceId++;

                    player.AOI.Update(RegionLocation.Position);
                }

                if (flags.HasFlag(ChangePositionFlags.Teleport))
                    RespawnPersistentAgents();
            }
            else
            {
                // If we are moving outside of our AOI, start a teleport and exit world.
                // The avatar will be put back into the world when all cells at the destination are loaded.
                if (!Verify.IsTrue(IsInWorld)) return ChangePositionResult.NotChanged;

                Region region = Region;
                if (!Verify.IsNotNull(region)) return ChangePositionResult.NotChanged;

                Cell cellAtPosition = region.GetCellAtPosition(position.Value);
                if (!Verify.IsNotNull(cellAtPosition)) return ChangePositionResult.NotChanged;

                player.BeginTeleport(RegionLocation.RegionId, position.Value, orientation != null ? orientation.Value : Orientation.Zero);
                ConditionCollection.RemoveCancelOnIntraRegionTeleportConditions();
                ExitWorld();
                player.AOI.Update(position.Value);
                result = ChangePositionResult.Teleport;
            }

            if (result == ChangePositionResult.PositionChanged)
            {
                player.DiscoverMapPosition(position.Value);
                player.UpdateSpawnMap(position.Value);
            }

            return result;
        }

        public override void OnKilled(WorldEntity killer, KillFlags killFlags, WorldEntity directKiller)
        {
            CancelPendingAction();

            // Revert transform
            if (CurrentTransformMode != PrototypeId.Invalid)
            {
                EventScheduler scheduler = Game.GameEventScheduler;
                scheduler.CancelEvent(_transformModeExitPowerEvent);
                scheduler.CancelEvent(_transformModeChangeEvent);

                DoTransformModeChangeCallback(PrototypeId.Invalid, CurrentTransformMode);
            }

            base.OnKilled(killer, killFlags, directKiller);

            // Deplete resources if needed
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                if (primaryManaBehaviorProto.DepleteOnDeath)
                    Properties.RemoveProperty(new(PropertyEnum.Endurance, primaryManaBehaviorProto.ManaType));
            }

            SecondaryResourceManaBehaviorPrototype secondaryManaBehaviorProto = GetSecondaryResourceManaBehavior();
            if (secondaryManaBehaviorProto != null && secondaryManaBehaviorProto.DepleteOnDeath)
                Properties.RemoveProperty(PropertyEnum.SecondaryResource);

            Properties.RemoveProperty(PropertyEnum.NumMissionAllies);

            // Set up death release timeout
            Game.GameEventScheduler.CancelEvent(_deathDialogEvent);

            AvatarOnKilledInfoPrototype onKilledInfoProto = Region?.GetAvatarOnKilledInfo();
            if (Verify.IsNotNull(onKilledInfoProto))
                ScheduleEntityEvent(_deathDialogEvent, TimeSpan.FromMilliseconds(onKilledInfoProto.DeathReleaseTimeoutMS));
        }

        public override bool Resurrect()
        {
            Properties[PropertyEnum.HasResurrectPending] = false;

            bool success = base.Resurrect();

            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                ManaType manaType = primaryManaBehaviorProto.ManaType;
                float endurance = primaryManaBehaviorProto.StartsEmpty ? 0f : Properties[PropertyEnum.EnduranceMax, manaType];
                Properties[PropertyEnum.Endurance, manaType] = endurance;
            }

            Game.GameEventScheduler.CancelEvent(_deathDialogEvent);

            return success;
        }

        public void ResurrectOtherAvatar(Avatar targetAvatar)
        {
            if (targetAvatar == null || targetAvatar.IsDead == false)
                return;

            if (IsInWorld == false)
                return;

            if (targetAvatar.Id == Properties[PropertyEnum.PendingResurrectEntityId])
                return;

            PrototypeId resurrectOtherEntityPower = AvatarPrototype.ResurrectOtherEntityPower;
            if (!Verify.IsTrue(resurrectOtherEntityPower != PrototypeId.Invalid)) return;

            PowerActivationSettings settings = new(targetAvatar.Id, targetAvatar.RegionLocation.Position, RegionLocation.Position);
            settings.Flags |= PowerActivationSettingsFlags.NotifyOwner;

            if (ActivatePower(resurrectOtherEntityPower, ref settings) == PowerUseResult.Success)
                Properties[PropertyEnum.PendingResurrectEntityId] = targetAvatar.Id;
;        }

        public bool DoDeathRelease(DeathReleaseRequestType requestType)
        {
            if (!Verify.IsTrue(Resurrect(), $"Failed to resurrect avatar {this}")) return false;

            // Move to waypoint or some other place depending on the request and the region prototype
            Region region = Region;
            if (!Verify.IsNotNull(region)) return false;

            Player owner = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(owner)) return false;

            if (region.MetaGames.Count > 0) 
            {
                var player = GetOwnerOfType<Player>();
                var manager = Game.EntityManager;
                foreach (var metagame in region.MetaGames)
                {
                    var pvp = manager.GetEntity<PvP>(metagame);
                    if (pvp == null) continue;
                    if (pvp.OnResurrect(player)) return true;
                }
            }

            switch (requestType)
            {
                case DeathReleaseRequestType.Checkpoint:
                    AvatarOnKilledInfoPrototype onKilledInfoProto = region.GetAvatarOnKilledInfo();
                    if (!Verify.IsNotNull(onKilledInfoProto)) return false;

                    if (onKilledInfoProto.DeathReleaseBehavior == DeathReleaseBehavior.ReturnToWaypoint)
                    {
                        // Find the target for our respawn teleport
                        PrototypeId deathReleaseTarget = FindDeathReleaseTarget(out PrototypeId regionProtoRefOverride);
                        if (!Verify.IsTrue(deathReleaseTarget != PrototypeId.Invalid)) return false;

                        RegionConnectionTargetPrototype targetProto = deathReleaseTarget.As<RegionConnectionTargetPrototype>();
                        if (!Verify.IsNotNull(targetProto)) return false;

                        PrototypeId regionProtoRef = regionProtoRefOverride != PrototypeId.Invalid ? regionProtoRefOverride : targetProto.Region;
                        PrototypeId areaProtoRef = targetProto.Area;
                        PrototypeId cellProtoRef = GameDatabase.GetDataRefByAsset(targetProto.Cell);
                        PrototypeId entityProtoRef = targetProto.Entity;

                        Player player = GetOwnerOfType<Player>();

                        using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
                        teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Resurrect);
                        return teleporter.TeleportToTarget(regionProtoRef, areaProtoRef, cellProtoRef, entityProtoRef);
                    }
                    else 
                    {
                        Verify.IsTrue(false, $"Unimplemented behavior {onKilledInfoProto.DeathReleaseBehavior}");
                        return false;
                    }

                case DeathReleaseRequestType.Corpse:
                    // No need to move.
                    return true;

                default:
                    Verify.IsTrue(false, $"Unimplemented request type {requestType}");
                    return false;
            }
        }

        public bool ResurrectRequest(ulong resurrectorId)
        {
            if (Properties[PropertyEnum.HasResurrectPending])
                return true;

            if (!Verify.IsTrue(resurrectorId != InvalidId)) return false;

            AvatarOnKilledInfoPrototype onKilledInfoProto = Region?.GetAvatarOnKilledInfo();
            if (!Verify.IsNotNull(onKilledInfoProto)) return false;

            Game.GameEventScheduler.CancelEvent(_deathDialogEvent);
            ScheduleEntityEvent(_deathDialogEvent, TimeSpan.FromMilliseconds(onKilledInfoProto.ResurrectionTimeoutMS));

            Properties[PropertyEnum.HasResurrectPending] = true;

            var resurrectRequestMessage = NetMessageOnResurrectRequest.CreateBuilder()
                .SetTargetId(Id)
                .SetResurrectorId(resurrectorId)
                .Build();

            Game.NetworkManager.SendMessageToInterested(resurrectRequestMessage, this, AOINetworkPolicyValues.AOIChannelProximity);

            return true;
        }

        public void ResurrectDecline()
        {
            Properties[PropertyEnum.HasResurrectPending] = false;

            var resurrectDeclineMessage = NetMessageOnResurrectDecline.CreateBuilder()
                .SetTargetId(Id)
                .Build();

            Game.NetworkManager.SendMessageToInterested(resurrectDeclineMessage, this, AOINetworkPolicyValues.AOIChannelProximity);
        }

        protected override void ResurrectFromOther(WorldEntity ultimateOwner)
        {
            if (!Verify.IsNotNull(ultimateOwner)) return;

            if (ultimateOwner is Avatar && ultimateOwner.Properties[PropertyEnum.PendingResurrectEntityId] == Id)
            {
                // Ask this player for confirmation if this is a resurrect from another player.
                ultimateOwner.Properties.RemoveProperty(PropertyEnum.PendingResurrectEntityId);
                ResurrectRequest(ultimateOwner.Id);
            }
            else
            {
                // Apply resurrection from other sources immediately.
                Resurrect();
            }
        }

        private PrototypeId FindDeathReleaseTarget(out PrototypeId regionProtoRefOverride)
        {
            regionProtoRefOverride = PrototypeId.Invalid;

            Region region = Region;
            if (!Verify.IsNotNull(region)) return PrototypeId.Invalid;

            Area area = Area;
            if (!Verify.IsNotNull(area)) return PrototypeId.Invalid;

            Cell cell = Cell;
            if (!Verify.IsNotNull(cell)) return PrototypeId.Invalid;

            Player player = GetOwnerOfType<Player>();

            // Apply region overrides to terminal targets
            if (region.Prototype.DailyCheckpointStartTarget)
                regionProtoRefOverride = region.PrototypeDataRef;

            // Check if there is a hotspot override
            if (player != null)
            {
                PrototypeId respawnTarget = GetRespawHotspotOverrideTarget(player);
                if (respawnTarget != PrototypeId.Invalid)
                    return respawnTarget;
            }

            // Check if there is RegionStartTargetOverride property
            PrototypeId startTargetRef = region.Properties[PropertyEnum.RegionStartTargetOverride];
            if (startTargetRef != PrototypeId.Invalid)
                return startTargetRef;

            // Check if there is an area / cell override
            PrototypeId areaRespawnOverride = area.GetRespawnOverride(cell);
            if (areaRespawnOverride != PrototypeId.Invalid)
                return areaRespawnOverride;

            // Check if there is DividedStartTarget
            if (region.GetDividedStartTarget(player, ref startTargetRef))
                return startTargetRef;

            // Check if there is a region-wide override
            if (region.Prototype.RespawnOverride != PrototypeId.Invalid)
                return region.Prototype.RespawnOverride;

            // Fall back to the region's start target as the last resort
            return region.Prototype.StartTarget;
        }

        private void DeathDialogCallback()
        {
            DoDeathRelease(DeathReleaseRequestType.Checkpoint);
        }

        public PrototypeId GetRespawHotspotOverrideTarget(Player player)
        {
            PrototypeId respawnTarget = PrototypeId.Invalid;

            var manager = Game.EntityManager;
            var position = RegionLocation.Position;
            float minDistance = float.MaxValue;

            foreach (var kvp in player.Properties.IteratePropertyRange(PropertyEnum.RespawnHotspotOverrideInst))
            {
                if ((ulong)kvp.Value == InvalidId) continue;
                var hotspot = manager.GetEntity<Hotspot>(kvp.Value);
                if (hotspot == null || hotspot.IsInWorld == false) continue;

                var center = hotspot.RegionLocation.Position;
                float distance = Vector3.Distance2D(position, center);
                if (distance < minDistance)
                {
                    minDistance = distance;
                    Property.FromParam(kvp.Key, 0, out respawnTarget);
                }
            }

            return respawnTarget;
        }

        public void SendSwitchToAvatarFailedMessage(SwitchToAvatarFailedReason reason)
        {
            var message = NetMessageSwitchToPendingNewAvatarFailed.CreateBuilder()
                .SetTargetId(Id)
                .SetReason(reason)
                .Build();

            Game.NetworkManager.SendMessageToInterested(message, this, AOINetworkPolicyValues.AOIChannelProximity | AOINetworkPolicyValues.AOIChannelOwner);
        }

        /// <summary>
        /// Checks if the provided position is valid to use as a start location. Chooses a random position nearby if it's not.
        /// Returns <see langword="true"/> if the position is valid or was successfully adjusted.
        /// </summary>c
        public static bool AdjustStartPositionIfNeeded(Region region, ref Vector3 position, bool checkOtherAvatars = false, float boundsRadius = 64f)
        {
            Bounds bounds = new();
            bounds.InitializeCapsule(boundsRadius, boundsRadius * 2f, BoundsCollisionType.Blocking, BoundsFlags.None);
            bounds.Center = position;

            PositionCheckFlags posFlags = PositionCheckFlags.CanBeBlockedEntity;
            if (checkOtherAvatars)
                posFlags |= PositionCheckFlags.CanBeBlockedAvatar;

            BlockingCheckFlags blockFlags = BlockingCheckFlags.CheckGroundMovementPowers | BlockingCheckFlags.CheckLanding | BlockingCheckFlags.CheckSpawns;

            // Do not modify the position if it's valid as is.
            if (region.IsLocationClear(ref bounds, Navi.PathFlags.Walk, posFlags, blockFlags))
                return true;

            // Try to pick a replacement position.
            if (region.ChooseRandomPositionNearPoint(ref bounds, Navi.PathFlags.Walk, posFlags, blockFlags & ~BlockingCheckFlags.CheckSpawns, 0f, 64f, out Vector3 newPosition, null, null, 50) == false)
                return false;

            position = newPosition;
            return true;
        }

        #endregion

        #region Teleports

        public void SetLastTownRegion(PrototypeId regionProtoRef)
        {
            Properties[PropertyEnum.LastTownRegion] = regionProtoRef;

            Player player = GetOwnerOfType<Player>();
            if (player != null)
                player.Properties[PropertyEnum.LastTownRegionForAccount] = regionProtoRef;
        }

        public bool ScheduleBodyslideTeleport()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            Region region = Region;
            if (!Verify.IsNotNull(region)) return false;

            Area area = Area;
            if (!Verify.IsNotNull(area)) return false;

            RegionPrototype regionProto = region.Prototype;
            if (!Verify.IsNotNull(regionProto)) return false;

            if (regionProto.Behavior != RegionBehavior.Town)    // -> To Town
            {
                if (regionProto.BodySliderOneWay == false)
                {
                    // Set bodyslider properties to be able to return to where we left
                    player.Properties[PropertyEnum.BodySliderRegionId] = region.Id;
                    player.Properties[PropertyEnum.BodySliderRegionRef] = region.PrototypeDataRef;
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                    player.Properties[PropertyEnum.BodySliderDifficultyRef] = region.DifficultyTierRef;
#endif
                    player.Properties[PropertyEnum.BodySliderRegionSeed] = region.RandomSeed;
                    player.Properties[PropertyEnum.BodySliderAreaRef] = area.PrototypeDataRef;
                    player.Properties[PropertyEnum.BodySliderRegionPos] = RegionLocation.Position;
                }
                else
                {
                    // No return here
                    player.RemoveBodysliderProperties();
                }

                ScheduleEntityEvent(_bodyslideTeleportToTownEvent, TimeSpan.Zero);
            }
            else if (player.HasBodysliderProperties())          // <- From Town
            {
                // From town
                ScheduleEntityEvent(_bodyslideTeleportFromTownEvent, TimeSpan.Zero);
            }

            return true;
        }

        public void SchedulePowerTeleport(PrototypeId targetProtoRef, TimeSpan delay)
        {
            if (_powerTeleportEvent.IsValid)
                Game.GameEventScheduler.CancelEvent(_powerTeleportEvent);

            if (IsDead)
                Resurrect();

            ScheduleEntityEvent(_powerTeleportEvent, delay, targetProtoRef);
        }

        private bool DoBodyslideTeleportToTown()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            PrototypeId bodyslideTargetRef = Bodyslider.GetBodyslideTargetRef(player);
            if (!Verify.IsTrue(bodyslideTargetRef != PrototypeId.Invalid)) return false;

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Bodyslide);
            return teleporter.TeleportToTarget(bodyslideTargetRef);
        }

        private bool DoBodyslideTeleportFromTown()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            ulong regionId = player.Properties[PropertyEnum.BodySliderRegionId];
            Vector3 position = player.Properties[PropertyEnum.BodySliderRegionPos];
            player.RemoveBodysliderProperties();

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Bodyslide);
            return teleporter.TeleportToRegionLocation(regionId, position);
        }

        private bool DoPowerTeleport(PrototypeId targetProtoRef)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Power);
            return teleporter.TeleportToTarget(targetProtoRef);
        }

        #endregion

        #region Powers

        public bool PerformPreInteractPower(WorldEntity target, bool hasDialog)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            if (IsExecutingPower)
                return false;

            WorldEntityPrototype targetProto = target.WorldEntityPrototype;
            if (!Verify.IsNotNull(targetProto)) return false;

            PowerPrototype powerProto = targetProto.PreInteractPower;
            if (powerProto == null)
                return false;

            PrototypeId powerRef = powerProto.DataRef;

            if (HasPowerInPowerCollection(powerRef) == false)
            {
                PowerIndexProperties indexProps = new(0, CharacterLevel, CombatLevel);
                if (!Verify.IsNotNull(AssignPower(powerRef, indexProps))) return false;
            }

            if (powerProto.Activation != PowerActivationType.Passive)
            {
                PowerActivationSettings settings = new(Id, RegionLocation.Position, RegionLocation.Position);
                settings.Flags |= PowerActivationSettingsFlags.NotifyOwner;
                PowerUseResult result = ActivatePower(powerRef, ref settings);
                if (!Verify.IsTrue(result == PowerUseResult.Success, $"Pre-interact power failed to activate! result={result}, power={powerProto}, player=[{player}], avatar=[{this}]"))
                    return false;
            }

            player.Properties[PropertyEnum.InteractTargetId] = target.Id;
            player.Properties[PropertyEnum.InteractHasDialog] = hasDialog;

            return true;
        }

        public bool PreInteractPowerEnd()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            ulong targetId = player.Properties[PropertyEnum.InteractTargetId];
            player.Properties.RemoveProperty(PropertyEnum.InteractTargetId);
            player.Properties.RemoveProperty(PropertyEnum.InteractHasDialog);

            WorldEntity targetEntity = Game.EntityManager.GetEntity<WorldEntity>(targetId);
            if (targetEntity == null)
                return false;

            player.Properties[PropertyEnum.InteractReadyForTargetId] = targetId;

            if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
            {
                player.SendMessage(NetMessageOnPreInteractPowerEnd.CreateBuilder()
                    .SetIdTargetEntity(targetId)
                    .SetAvatarIndex(0).Build());
            }

            return true;
        }

        public override bool IsMelee()
        {
            Power primarySlotPower = GetPowerInSlot(AbilitySlot.PrimaryAction);
            return primarySlotPower != null && primarySlotPower.IsMelee();
        }

        public override bool OnPowerAssigned(Power power)
        {
            if (base.OnPowerAssigned(power) == false)
                return false;

            // Set charges to max if the assigned power uses charges
            if (Properties.HasProperty(new PropertyId(PropertyEnum.PowerChargesMax, power.PrototypeDataRef)) == false)
            {
                GlobalsPrototype globalsPrototype = GameDatabase.GlobalsPrototype;
                if (!Verify.IsNotNull(globalsPrototype)) return false;

                int powerChargesMax = power.Properties[PropertyEnum.PowerChargesMax, globalsPrototype.PowerPrototype];
                if (powerChargesMax > 0)
                {
                    PowerPrototype powerProto = power.Prototype;
                    Verify.IsTrue(powerProto != null && powerProto.CooldownOnPlayer == false, $"CooldownOnPlayer not supported on power with charges.\n{power}");

                    Properties[PropertyEnum.PowerChargesAvailable, power.PrototypeDataRef] = powerChargesMax;
                    Properties[PropertyEnum.PowerChargesMax, power.PrototypeDataRef] = powerChargesMax;
                }
            }

            return true;
        }

        public override bool OnPowerUnassigned(Power power)
        {
            if (base.OnPowerUnassigned(power) == false)
                return false;

            if (_pendingAction.PowerProtoRef == power.PrototypeDataRef)
                CancelPendingAction();

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            // This fixes PowerChargesMaxBonusForKwd.
            if (GetPowerChargesMax(power.PrototypeDataRef) > 0)
                Properties.RemoveProperty(new(PropertyEnum.PowerChargesMaxBonus, power.PrototypeDataRef));
#endif

            return true;
        }

        public override void OnPowerEnded(Power power, EndPowerFlags flags)
        {
            base.OnPowerEnded(power, flags);

            PowerPrototype powerProto = power.Prototype;
            if (powerProto.DisableEnduranceRegenTypes.HasValue())
            {
                if (powerProto.DisableEnduranceRegenOnActivate && powerProto.DisableEnduranceRegenOnEnd == false)
                {
                    foreach (ManaType manaType in powerProto.DisableEnduranceRegenTypes)
                        EnableEnduranceRegen(manaType);
                }
                else if (powerProto.DisableEnduranceRegenOnEnd)
                {
                    foreach (ManaType manaType in powerProto.DisableEnduranceRegenTypes)
                    {
                        // Disable endurance regen
                        Properties[PropertyEnum.DisableEnduranceRegen, manaType] = true;

                        // Schedule regen re-enablement
                        int index = (int)manaType;

                        if (_enableEnduranceRegenEvents[index] == null)
                            _enableEnduranceRegenEvents[index] = new();
                        else
                            Game.GameEventScheduler?.CancelEvent(_enableEnduranceRegenEvents[index]);

                        // Schedule the next update tick
                        TimeSpan delay = TimeSpan.FromMilliseconds(GameDatabase.GlobalsPrototype.DisableEndurRegenOnPowerEndMS);
                        ScheduleEntityEvent(_enableEnduranceRegenEvents[index], delay, manaType);
                    }
                }
            }
        }

        public override PowerUseResult ActivatePower(PrototypeId powerRef, ref PowerActivationSettings settings)
        {
            // Check if we have the power before the main validation in case there is lag
            Power power = GetPower(powerRef);
            if (power == null)
                return PowerUseResult.AbilityMissing;

            return base.ActivatePower(powerRef, ref settings);
        }

        protected override PowerUseResult ActivatePower(Power power, ref PowerActivationSettings settings)
        {
            PrototypeId powerRef = power.PrototypeDataRef;

            // Handle edge cases related to continuous powers and conflicting inputs.
            // In many ways this mirrors the behavior of CAvatar::TryActivatePower().

            PowerUseResult result = CanActivatePower(power, settings.TargetEntityId, settings.TargetPosition, settings.Flags, settings.ItemSourceId);

            Power activePower = ActivePower;

            // This is a continuous power that will be activated later
            if (result == PowerUseResult.MinimumReactivateTime && activePower != null && powerRef == ContinuousPowerDataRef)
                return result;

            if ((result == PowerUseResult.PowerInProgress || result == PowerUseResult.MinimumReactivateTime) && activePower != null)
            {
                // Another continuous power case that will be activated on its own later
                if (powerRef == activePower.PrototypeDataRef && powerRef == ContinuousPowerDataRef)
                    return result;

                // Try to end the current power if it's different
                if (powerRef != activePower.PrototypeDataRef)
                {
                    EndPowerFlags endPowerFlags = EndPowerFlags.ExplicitCancel | EndPowerFlags.ClientRequest;

                    // Interrupt movement client-side (the client is movement authoritative for avatars)
                    if (IsMovementAuthoritative == false && power.IsPartOfAMovementPower())
                        endPowerFlags |= EndPowerFlags.Interrupting;

                    activePower.EndPower(endPowerFlags);
                }

                // Now do this again
                PowerUseResult secondTryResult = CanActivatePower(power, settings.TargetEntityId, settings.TargetPosition, settings.Flags, settings.ItemSourceId);
                if (secondTryResult != PowerUseResult.Success)
                {
                    // If we failed to cancel the current power, try to delay the activation of the new power

                    if (power.GetPowerCategory() == PowerCategoryType.NormalPower)
                    {
                        // This messy thing is coming straight from the client.
                        // The end result is that we set pending action that will be activated in ActivatePostPowerAction().
                        if (powerRef != ActivePowerRef || _pendingAction.PendingActionState != PendingActionState.WaitingForPrevPower)
                        {
                            // Activate the power that's non-recurring and different from the current one after the current one ends (see )
                            if (powerRef != ActivePowerRef || power.IsRecurring() == false)
                            {
                                if (_pendingAction.PendingActionState != PendingActionState.WaitingForPrevPower || power.IsChannelingPower() == false || power.IsContinuous() == false)
                                {
                                    if (_pendingAction.PendingActionState != PendingActionState.WaitingForPrevPower || GetPowerSlot(powerRef) != AbilitySlot.PrimaryAction)
                                    {
                                        Vector3 targetPosition = settings.TargetPosition;
                                        if (power.IsMovementPower())
                                            targetPosition -= RegionLocation.Position;

                                        _pendingAction.SetData(PendingActionState.WaitingForPrevPower, powerRef, settings.TargetEntityId, targetPosition, settings.ItemSourceId);
                                        return result;
                                    }
                                }
                            }
                        }
                        else if (secondTryResult == PowerUseResult.MinimumReactivateTime)
                        {
                            // Delay reactivation of this power until it's over
                            TimeSpan timeSinceActivation = Game.CurrentTime - power.LastActivateGameTime;
                            TimeSpan delay = power.GetActivationTime() - timeSinceActivation;
                            DelayActivatePower(powerRef, delay, settings.TargetEntityId, settings.TargetPosition, settings.ItemSourceId);
                            return result;
                        }
                    }
                }
                else
                {
                    result = secondTryResult;
                }
            }

            // Edge case for toggled power activations during fullscreen movies
            bool toggleAutoActiveDuringFullscreenMovie = result == PowerUseResult.FullscreenMovie &&
                settings.Flags.HasFlag(PowerActivationSettingsFlags.AutoActivate)
                && power.IsToggled();

            // Failed validation despite everything above, clean up and bail out
            if (result != PowerUseResult.Success && result != PowerUseResult.TargetIsMissing && toggleAutoActiveDuringFullscreenMovie == false)
            {
                // Notify the client
                SendActivatePowerFailedMessage(powerRef, result);

                // Clean up throwable powers
                if (power.IsThrowablePower() || power.GetPowerCategory() == PowerCategoryType.ThrowableCancelPower)
                    UnassignPower(powerRef);

                return result;
            }

            // Now do the actual activation
            result = base.ActivatePower(power, ref settings);

            if (result == PowerUseResult.Success)
            {
                PowerPrototype powerProto = power.Prototype;

                // Stop endurance regen if needed
                if (powerProto.DisableEnduranceRegenTypes.HasValue() && powerProto.DisableEnduranceRegenOnActivate)
                {
                    foreach (ManaType manaType in powerProto.DisableEnduranceRegenTypes)
                    {
                        Properties[PropertyEnum.DisableEnduranceRegen, manaType] = true;

                        // Cancel scheduled re-enablement (this will be rescheduled after the power is over)
                        int index = (int)manaType;

                        if (_enableEnduranceRegenEvents[index] != null)
                            Game.GameEventScheduler?.CancelEvent(_enableEnduranceRegenEvents[index]);
                    }
                }

                // Invoke the AvatarUsedPowerEvent
                Player player = GetOwnerOfType<Player>();
                Region region = Region;
                if (player != null && region != null)
                {
                    region.AvatarUsedPowerEvent.Invoke(new(player, this, powerRef, settings.TargetEntityId));

                    if (powerProto.PowerCategory == PowerCategoryType.EmotePower)
                        region.EmotePerformedEvent.Invoke(new(player, powerRef));
                }
            }
            else
            {
                // Activation failed despite the validation, something went wrong
                Verify.IsTrue(false, $"Activation failed for power [{power}] on [{this}] despite passing preliminary validation!");
                SendActivatePowerFailedMessage(powerRef, result);
            }

            return result;
        }

        public override PowerUseResult CanTriggerPower(PowerPrototype powerProto, Power power, PowerActivationSettingsFlags flags)
        {
            if (PendingActionState == PendingActionState.FindingLandingSpot)
                return PowerUseResult.NoFlyingUse;

            if (powerProto.Activation != PowerActivationType.Passive)
            {
                // Do not allow any non-passive powers other than throw cancel when we are throwing
                Power throwablePower = GetThrowablePower();
                if (throwablePower != null && throwablePower.Prototype != powerProto)
                {
                    Power throwCancelPower = GetThrowableCancelPower();
                    if (!Verify.IsNotNull(throwCancelPower)) return PowerUseResult.GenericError;
                    
                    if (throwCancelPower.Prototype != powerProto)
                        return PowerUseResult.PowerInProgress;
                }
            }

            if (IsPowerAllowedInCurrentTransformMode(powerProto.DataRef) == false)
                return PowerUseResult.NotAllowedByTransformMode;

            return base.CanTriggerPower(powerProto, power, flags);
        }

        public override void ActivatePostPowerAction(Power power, EndPowerFlags flags)
        {
            // Clean up the property used for resurrecting other avatars if needed.
            if (power.PrototypeDataRef == AvatarPrototype.ResurrectOtherEntityPower)
                Properties.RemoveProperty(PropertyEnum.PendingResurrectEntityId);

            // Try to activate pending action (see CAvatar::ActivatePostPowerAction() for reference)
            if (ActivePowerRef == PrototypeId.Invalid && power.IsProcEffect() == false && power.TriggersComboPowerOnEvent(PowerEventType.OnPowerEnd) == false)
            {
                PrototypeId pendingPowerProtoRef = _pendingAction.PowerProtoRef;
                if (pendingPowerProtoRef != PrototypeId.Invalid && IsInPendingActionState(PendingActionState.WaitingForPrevPower))
                {
                    Power nextPower = GetPower(pendingPowerProtoRef);
                    if (!Verify.IsNotNull(nextPower)) return;

                    PowerActivationSettings settings = new();
                    FixupPendingActivateSettings(nextPower, ref settings);

                    CancelPendingAction();

                    PowerUseResult result = CanActivatePower(nextPower, settings.TargetEntityId, settings.TargetPosition);
                    if (result == PowerUseResult.Success)
                        ActivatePower(nextPower, ref settings);
                    else
                        SendActivatePowerFailedMessage(nextPower.PrototypeDataRef, result);
                }
            }

            // Base implementation from common code below
            base.ActivatePostPowerAction(power, flags);

            // Try to reactivate the current continuous power
            if (_continuousPowerData.PowerProtoRef == PrototypeId.Invalid)
                return;

            if (power.IsProcEffect() || power.IsItemPower())
                return;

            if (_continuousPowerData.PowerProtoRef == power.PrototypeDataRef && power.TriggersComboPowerOnEvent(PowerEventType.OnPowerEnd))
                return;

            if (flags.HasFlag(EndPowerFlags.ExplicitCancel) && power.IsRecurring() == false)
                return;

            if (flags.HasFlag(EndPowerFlags.ExitWorld) || flags.HasFlag(EndPowerFlags.Unassign))
                return;

            CheckContinuousPower();
        }

        public override void UpdateRecurringPowerApplication(PowerApplication powerApplication, PrototypeId powerProtoRef)
        {
            base.UpdateRecurringPowerApplication(powerApplication, powerProtoRef);

            // Update target from continuous power
            if (powerProtoRef == _continuousPowerData.PowerProtoRef)
            {
                powerApplication.TargetEntityId = _continuousPowerData.TargetId;
                powerApplication.TargetPosition = _continuousPowerData.TargetPosition;
            }
        }

        public override bool ShouldContinueRecurringPower(Power power, ref EndPowerFlags flags)
        {
            if (base.ShouldContinueRecurringPower(power, ref flags) == false)
                return false;

            if (!Verify.IsNotNull(power)) return false;

            // Check endurance (mana) costs
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                float endurance = Properties[PropertyEnum.Endurance, primaryManaBehaviorProto.ManaType];
                float enduranceCost = power.GetEnduranceCost(primaryManaBehaviorProto.ManaType, true);

                if (endurance < enduranceCost)
                {
                    flags |= EndPowerFlags.ExplicitCancel | EndPowerFlags.NotEnoughEndurance;
                    return false;
                }
            }

            // Check if continuous power changed
            if (ContinuousPowerDataRef != power.PrototypeDataRef)
            {
                TimeSpan timeSinceLastActivation = Game.CurrentTime - power.LastActivateGameTime;

                if (power.GetChannelMinTime() > timeSinceLastActivation)
                    return true;

                flags |= EndPowerFlags.ExplicitCancel;
                return false;
            }

            // Check the power's CanTriggerEval
            return power.CheckCanTriggerEval();
        }

#if GAME_VERSION_1_53
        protected override void InitializeProcEffectPowers()
        {
            base.InitializeProcEffectPowers();

            if (_equipmentSets != null)
            {
                foreach (var kvp in _equipmentSets)
                {
                    int maxEntryIndex = kvp.Value.MaxEntryIndex;
                    List<PropertyCollection> perEntryProps = kvp.Value.PerEntryProperties;

                    if (!Verify.IsNotNull(perEntryProps))
                        continue;

                    if (maxEntryIndex < 0)
                        continue;

                    for (int i = 0; i <= maxEntryIndex; i++)
                    {
                        if (!Verify.IsTrue(i < perEntryProps.Count))
                            continue;

                        PropertyCollection props = perEntryProps[i];
                        if (!Verify.IsNotNull(props))
                            continue;

                        UpdateProcEffectPowers(props, true);
                    }
                }
            }
        }
#endif

        public void SetContinuousPower(PrototypeId powerProtoRef, ulong targetId, Vector3 targetPosition, int randomSeed, bool notifyOwner)
        {
            // Validate client input
            Power power = GetPower(powerProtoRef);

            if (powerProtoRef != PrototypeId.Invalid && power == null)
                return;

            if (power != null && ((power.IsContinuous() || power.IsRecurring()) == false))
                return;

            // Check if anything changed
            bool noChanges = true;
            noChanges &= powerProtoRef == _continuousPowerData.PowerProtoRef;
            noChanges &= targetId == _continuousPowerData.TargetId;
            noChanges &= targetId == InvalidId && Vector3.DistanceSquared2D(_continuousPowerData.TargetPosition, targetPosition) <= 16f;
            if (noChanges)
                return;

            // Update data
            _continuousPowerData.SetData(powerProtoRef, targetId, targetPosition, InvalidId);
            _continuousPowerData.RandomSeed = randomSeed;

            if (_continuousPowerData.PowerProtoRef != PrototypeId.Invalid)
                ScheduleRecheckContinuousPower(StandardContinuousPowerRecheckDelay);

            // Notify clients
            PlayerConnectionManager networkManager = Game.NetworkManager;
            using var interestedClientListHandle = ListPool<PlayerConnection>.Get(out List<PlayerConnection> interestedClientList);
            if (networkManager.GetInterestedClients(interestedClientList, this, AOINetworkPolicyValues.AOIChannelProximity, notifyOwner == false))
            {
                var continuousPowerUpdateMessage = NetMessageContinuousPowerUpdateToClient.CreateBuilder()
                    .SetIdAvatar(Id)
                    .SetPowerPrototypeId((ulong)powerProtoRef)
                    .SetIdTargetEntity(targetId)
                    .SetTargetPosition(targetPosition.ToNetStructPoint3())
                    .SetRandomSeed((uint)randomSeed)
                    .Build();

                networkManager.SendMessageToMultiple(interestedClientList, continuousPowerUpdateMessage);
            }
        }

        public void ClearContinuousPower()
        {
            _continuousPowerData.SetData(PrototypeId.Invalid, InvalidId, Vector3.Zero, InvalidId);
            _continuousPowerData.RandomSeed = 0;

            if (_recheckContinuousPowerEvent.IsValid)
                Game.GameEventScheduler.CancelEvent(_recheckContinuousPowerEvent);
        }

        public void CheckContinuousPower()
        {
            // We could make this a bit cleaner with just a little bit of goto... After all... why not? Why shouldn't I?
            if (IsInWorld && _continuousPowerData.PowerProtoRef != PrototypeId.Invalid)
            {
                ulong targetId = _continuousPowerData.TargetId;
                Vector3 targetPosition = _continuousPowerData.TargetPosition;

                Power continuousPower = GetPower(_continuousPowerData.PowerProtoRef);
                if (!Verify.IsNotNull(continuousPower, $"Could not find continuous power to activate after previous power end.\nAvatar: {this}\nPower proto:{_continuousPowerData.PowerProtoRef.GetName()}"))
                    return;

                // We should either have no active power or the continuous powers needs to be recurring
                if (IsExecutingPower == false || (ActivePowerRef == _continuousPowerData.PowerProtoRef && continuousPower.IsRecurring()))
                {
                    WorldEntity target = Game.EntityManager.GetEntity<WorldEntity>(targetId);

                    bool targetIsValid = true;

                    bool targetIsAvailable = target != null && target.IsInWorld && target.IsTargetable(this);
                    if (continuousPower.NeedsTarget())
                    {
                        // The power needs a target and the specified target is not available
                        if (targetIsAvailable == false)
                            targetIsValid = false;
                    }
                    else if (targetId != InvalidId && targetIsAvailable == false)
                    {
                        // The power does not need a target, but it has one anyway, but it is not available
                        targetIsValid = false;
                    }

                    if (targetIsValid)
                    {
                        if (target?.RegionLocation.IsValid == true)
                        {
                            // Update target position
                            switch (continuousPower.GetTargetingShape())
                            {
                                case TargetingShapeType.Self:
                                case TargetingShapeType.SingleTarget:
                                    targetPosition = target.RegionLocation.Position;
                                    break;

                                case TargetingShapeType.SkillShot:
                                case TargetingShapeType.SkillShotAlongGround:
                                    if (continuousPower.AlwaysTargetsMousePosition() == false)
                                        targetPosition = target.RegionLocation.Position;
                                    break;

                                default:
                                    if (continuousPower.AlwaysTargetsMousePosition() == false)
                                        targetPosition = target.RegionLocation.ProjectToFloor();
                                    break;
                            }
                        }

                        if (continuousPower.IsActive && continuousPower.IsRecurring())
                        {
                            // Update target position for recurring powers
                            _continuousPowerData.SetData(_continuousPowerData.PowerProtoRef, _continuousPowerData.TargetId,
                                targetPosition, _continuousPowerData.SourceItemId);
                        }
                        else
                        {
                            // Activate the power again
                            PowerActivationSettings settings = new(targetId, targetPosition, RegionLocation.Position);
                            settings.PowerRandomSeed = _continuousPowerData.RandomSeed;
                            settings.Flags |= PowerActivationSettingsFlags.Continuous;

                            // Update random seed
                            GRandom random = new(_continuousPowerData.RandomSeed);
                            _continuousPowerData.RandomSeed = random.Next(0, 10000);

                            // We omit ActivateContinuousPower(), continuousPower.UpdateContinuousPowerActivationSettings()
                            // and onContinuousPowerResumed becaused they are not really needed on the server.

                            PowerUseResult result = CanActivatePower(continuousPower, targetId, targetPosition);
                            if (result == PowerUseResult.Success)
                                ActivatePower(continuousPower, ref settings);
                        }
                    }
                }

                // onContinuousPowerFailedActivate()
            }

            if (_continuousPowerData.PowerProtoRef != PrototypeId.Invalid)
                ScheduleRecheckContinuousPower(StandardContinuousPowerRecheckDelay);
        }

        public bool IsInPendingActionState(PendingActionState pendingActionState)
        {
            return _pendingAction.PendingActionState == pendingActionState;
        }

        public void CancelPendingAction()
        {
            _pendingAction.Clear();
        }

        public bool IsCombatActive()
        {
            if (Properties.HasProperty(PropertyEnum.LastInflictedDamageTime) == false)
                return false;

            Region region = Region;
            if (region == null)
                return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            TuningPrototype difficultyProto = region.TuningTable?.Prototype;
#else
            DifficultyPrototype difficultyProto = region.DifficultyTable?.Prototype;
#endif
            if (!Verify.IsNotNull(difficultyProto)) return false;

            TimeSpan timeSinceInflictedDamage = Game.CurrentTime - Properties[PropertyEnum.LastInflictedDamageTime];
            TimeSpan inflictedDamageTimer = TimeSpan.FromSeconds(difficultyProto.PlayerInflictedDamageTimerSec);

            return timeSinceInflictedDamage <= inflictedDamageTimer;
        }

        public override TimeSpan GetPowerInterruptCooldown(PowerPrototype powerProto)
        {
            // Not interrupt cooldowns for avatars
            return TimeSpan.Zero;
        }

        public override bool HasPowerWithKeyword(PowerPrototype powerProto, PrototypeId keywordProtoRef)
        {
            KeywordPrototype keywordPrototype = GameDatabase.GetPrototype<KeywordPrototype>(keywordProtoRef);
            if (!Verify.IsNotNull(keywordPrototype)) return false;

            // Check if the assigned power has the specified keyword
            Power power = GetPower(powerProto.DataRef);
            if (power != null)
                return power.HasKeyword(keywordPrototype);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            // Check if there are any keyword override in our properties
            int powerKeywordChange = Properties[PropertyEnum.PowerKeywordChange, powerProto.DataRef, keywordProtoRef];

            return powerKeywordChange == (int)TriBool.True || (powerProto.HasKeyword(keywordPrototype) && powerKeywordChange != (int)TriBool.False);
#else
            return powerProto.HasKeyword(keywordPrototype);
#endif
        }

        public bool IsValidTargetForCurrentPower(WorldEntity target)
        {
            if (_pendingAction.PowerProtoRef != PrototypeId.Invalid && IsInPendingActionState(PendingActionState.Targeting))
            {
                var power = GetPower(_pendingAction.PowerProtoRef);
                if (power == null) return false;
                return power.IsValidTarget(target);
            }
            else
                return IsHostileTo(target);
        }

        public bool InitPowerFromCreationItem(Item item)
        {
            if (!Verify.IsTrue(item.GetOwnerOfType<Player>() == GetOwnerOfType<Player>())) return false;

            if (!Verify.IsTrue(item.GetPowerGranted(out PrototypeId powerProtoRef))) return false;
            if (!Verify.IsTrue(powerProtoRef != PrototypeId.Invalid)) return false;

            Power power = GetPower(powerProtoRef);
            if (power == null)
                return false;

            power.Properties[PropertyEnum.ItemLevel] = item.Properties[PropertyEnum.ItemLevel];
            return true;
        }

        public ulong FindAbilityItem(ItemPrototype itemProto, ulong skipItemId = InvalidId)
        {
            using var inventoryListHandle = ListPool<Inventory>.Get(out List<Inventory> inventoryList);

            // Add equipment inventories
            foreach (Inventory inventory in new InventoryIterator(this, InventoryIterationFlags.Equipment))
                inventoryList.Add(inventory);

            // Add general inventories if needed
            if (itemProto.AbilitySettings == null || itemProto.AbilitySettings.OnlySlottableWhileEquipped == false)
            {
                Player playerOwner = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(playerOwner)) return InvalidId;

                foreach (Inventory inventory in new InventoryIterator(playerOwner, InventoryIterationFlags.PlayerGeneral | InventoryIterationFlags.PlayerGeneralExtra))
                    inventoryList.Add(inventory);
            }

            // Do the search
            EntityManager entityManager = Game.EntityManager;

            foreach (Inventory inventory in inventoryList)
            {
                foreach (var entry in inventory)
                {
                    ulong itemId = entry.Id;

                    Item item = entityManager.GetEntity<Item>(itemId);
                    if (!Verify.IsNotNull(item))
                        continue;

                    if (item.PrototypeDataRef != itemProto.DataRef)
                        continue;

                    if (skipItemId != InvalidId && itemId == skipItemId)
                        continue;

                    return itemId;
                }
            }

            return InvalidId;
        }

        public ulong FindOwnedItemThatGrantsPower(PrototypeId powerProtoRef)
        {
            ulong itemId = InvalidId;

            // Search avatar equipment
            foreach (Inventory inventory in new InventoryIterator(this, InventoryIterationFlags.Equipment))
            {
                itemId = FindOwnedItemThatGrantsPowerHelper(powerProtoRef, inventory);
                if (itemId != InvalidId)
                    return itemId;
            }

            // Search the player's general inventories
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return InvalidId;

            foreach (Inventory inventory in new InventoryIterator(player, InventoryIterationFlags.PlayerGeneral | InventoryIterationFlags.PlayerGeneralExtra))
            {
                itemId = FindOwnedItemThatGrantsPowerHelper(powerProtoRef, inventory);
                if (itemId != InvalidId)
                    return itemId;
            }

            return itemId;
        }

        private ulong FindOwnedItemThatGrantsPowerHelper(PrototypeId powerProtoRef, Inventory inventory)
        {
            EntityManager entityManager = Game.EntityManager;

            foreach (var entry in inventory)
            {
                Item item = entityManager.GetEntity<Item>(entry.Id);
                if (!Verify.IsNotNull(item))
                    continue;

                if (item.GetPowerGranted(out PrototypeId powerGrantedProtoRef) && powerGrantedProtoRef == powerProtoRef)
                    return item.Id;
            }

            return InvalidId;
        }

        private bool InitializePowers()
        {
            PowerIndexProperties defaultIndexProps = new(0, CharacterLevel, CombatLevel);

            AssignGameFunctionPowers(defaultIndexProps);

            // Initialize resources
            InitializePrimaryManaBehaviors();
            InitializeSecondaryManaBehaviors();

            AssignItemPowers();

            AssignEmotePowers(defaultIndexProps);

            // Assign hidden passive powers (this needs to happen before updating power progression powers)
            AssignHiddenPassivePowers(defaultIndexProps);

            UpdatePowerProgressionPowers(false);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            UpdateTravelPower();
#endif

            return true;
        }

        private bool AssignGameFunctionPowers(in PowerIndexProperties indexProps)
        {
            AvatarPrototype avatarPrototype = AvatarPrototype;

            // Add game function powers (the order is the same as captured packets)
            AssignPower(GameDatabase.GlobalsPrototype.AvatarSwapChannelPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.AvatarSwapInPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.ReturnToHubPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.ReturnToFieldPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.TeleportToPartyMemberPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.TeamUpSummonPower, indexProps);
            AssignPower(GameDatabase.GlobalsPrototype.PetTechVacuumPower, indexProps);
            AssignPower(avatarPrototype.ResurrectOtherEntityPower, indexProps);
            AssignPower(avatarPrototype.StatsPower, indexProps);
            ScheduleStatsPowerRefresh();
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            AssignPower(GameDatabase.GlobalsPrototype.AvatarHealPower, indexProps);
#endif

            return true;
        }

        private bool AssignItemPowers()
        {
            // This has similar structure to FindAbilityItem()
            Player playerOwner = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(playerOwner)) return false;

            using var inventoryListHandle = ListPool<Inventory>.Get(out List<Inventory> inventoryList);

            // Add equipment inventories
            foreach (Inventory inventory in new InventoryIterator(this, InventoryIterationFlags.Equipment))
                inventoryList.Add(inventory);

            // Add general inventories
            foreach (Inventory inventory in new InventoryIterator(playerOwner, InventoryIterationFlags.PlayerGeneral | InventoryIterationFlags.PlayerGeneralExtra))
                inventoryList.Add(inventory);

            EntityManager entityManager = Game.EntityManager;
            int characterLevel = CharacterLevel;
            int combatLevel = CombatLevel;

            foreach (Inventory inventory in inventoryList)
            {
                foreach (var entry in inventory)
                {
                    ulong itemId = entry.Id;

                    Item item = entityManager.GetEntity<Item>(itemId);
                    if (!Verify.IsNotNull(item))
                        continue;

                    ItemPrototype itemProto = item.ItemPrototype;
                    if (!Verify.IsNotNull(itemProto))
                        continue;

                    PrototypeId itemPowerProtoRef = PrototypeId.Invalid;

                    PrototypeId onUsePowerProtoRef = item.OnUsePower;
                    PrototypeId onEquipPowerProtoRef = item.OnEquipPower;

                    if (onUsePowerProtoRef != PrototypeId.Invalid)
                    {
                        if (itemProto.AbilitySettings == null ||
                            itemProto.AbilitySettings.OnlySlottableWhileEquipped == false ||
                            inventory.IsEquipment)
                        {
                            itemPowerProtoRef = onUsePowerProtoRef;
                        }
                    }
                    else if (onEquipPowerProtoRef != PrototypeId.Invalid)
                    {
                        if (inventory.IsEquipment)
                            itemPowerProtoRef = onEquipPowerProtoRef;
                    }

                    if (itemPowerProtoRef != PrototypeId.Invalid && GetPower(itemPowerProtoRef) == null)
                    {
                        int itemLevel = item.Properties[PropertyEnum.ItemLevel];
                        float itemVariation = item.Properties[PropertyEnum.ItemVariation];
                        PowerIndexProperties indexProps = new(0, characterLevel, combatLevel, itemLevel, itemVariation);

                        Power itemPower = AssignPower(itemPowerProtoRef, indexProps);
                        Verify.IsNotNull(itemPower, $"Failed to assign item power {itemPowerProtoRef.GetName()} to avatar {this}");
                    }
                }
            }

            return true;
        }

        private bool AssignEmotePowers(in PowerIndexProperties indexProps)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            PlayerPrototype playerPrototype = player.Prototype as PlayerPrototype;

            // Starting emotes
            foreach (AbilityAssignmentPrototype emoteAssignment in playerPrototype.StartingEmotes)
            {
                PrototypeId emoteProtoRef = emoteAssignment.Ability;
                if (GetPower(emoteProtoRef) != null)
                    continue;

                Power emotePower = AssignPower(emoteProtoRef, indexProps);
                Verify.IsNotNull(emotePower, $"Failed to assign starting emote {emoteProtoRef.GetName()} to {this}");
            }

            // Unlockable emotes
            foreach (var kvp in player.Properties.IteratePropertyRange(PropertyEnum.AvatarEmoteUnlocked, PrototypeDataRef))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId emoteProtoRef);
                if (GetPower(emoteProtoRef) != null)
                    continue;

                Power emotePower = AssignPower(emoteProtoRef, indexProps);
                Verify.IsNotNull(emotePower, $"Failed to assign unlockable emote {GameDatabase.GetPrototypeName(emoteProtoRef)} to {this}");
            }

            return true;
        }

        private bool AssignHiddenPassivePowers(in PowerIndexProperties indexProps)
        {
            AvatarPrototype avatarPrototype = AvatarPrototype;

            if (avatarPrototype.HiddenPassivePowers.HasValue())
            {
                foreach (AbilityAssignmentPrototype abilityAssignmentProto in avatarPrototype.HiddenPassivePowers)
                {
                    if (GetPower(abilityAssignmentProto.Ability) == null)
                        AssignPower(abilityAssignmentProto.Ability, indexProps);
                }
            }

            return true;
        }

        private void AssignRegionPowers()
        {
            Region region = Region;
            if (region == null)
                return;

            // Assign and activate region powers
            PowerIndexProperties indexProps = new(0, CharacterLevel, CombatLevel);
            
            foreach (var kvp in region.Properties.IteratePropertyRange(PropertyEnum.RegionAvatarPower))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                if (powerProtoRef == PrototypeId.Invalid)
                    continue;

                if (AssignPower(powerProtoRef, indexProps) == null)
                    continue;

                // Force activate this power
                PowerActivationSettings settings = new(Id, Vector3.Zero, RegionLocation.Position);
                settings.Flags |= PowerActivationSettingsFlags.NotifyOwner;

                PowerUseResult result = ActivatePower(powerProtoRef, ref settings);
                Verify.IsTrue(result == PowerUseResult.Success, $"Failed to activate power {powerProtoRef.GetName()} in region [{region}]");
            }

            // Assign metagame bodyslide overrides (e.g. for PvP)
            EntityManager entityManager = Game.EntityManager;
            foreach (ulong metaGameId in Region.MetaGames)
            {
                MetaGame metaGame = entityManager.GetEntity<MetaGame>(metaGameId);
                if (metaGame == null)
                    continue;

                MetaGamePrototype metaGameProto = metaGame.MetaGamePrototype;
                if (metaGameProto == null || metaGameProto.BodysliderOverride == PrototypeId.Invalid)
                    continue;

                AssignPower(metaGameProto.BodysliderOverride, new());
            }
        }

        private bool RestoreSelfAppliedPowerConditions()
        {
            // Powers are unassigned when avatar exits world, but the conditions remain.
            // We need to reconnect existing conditions to the newly reassigned powers.

            ConditionCollection conditionCollection = ConditionCollection;
            if (!Verify.IsNotNull(conditionCollection)) return false;

            using var conditionCleanupListHandle = ListPool<ulong>.Get(out List<ulong> conditionCleanupList);

            // Try to restore condition connections for self-applied powers
            foreach (Condition condition in ConditionCollection.IterateConditions(false))
            {
                PowerPrototype powerProto = condition.CreatorPowerPrototype;
                if (powerProto == null)
                    continue;

                if (Power.GetTargetingShape(powerProto) != TargetingShapeType.Self)
                    continue;

                if (conditionCollection.TryRestorePowerCondition(condition, this) == false)
                    conditionCleanupList.Add(condition.Id);
            }

            // Clean up conditions that are no longer valid
            foreach (ulong conditionId in conditionCleanupList)
                conditionCollection.RemoveCondition(conditionId);

            return true;
        }

        protected override bool CanThrow(WorldEntity throwableEntity)
        {
            if (!Verify.IsNotNull(throwableEntity)) return false;

            PrototypeId throwablePowerProtoRef = throwableEntity.Properties[PropertyEnum.ThrowablePower];
            PowerPrototype throwablePowerProto = throwablePowerProtoRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(throwablePowerProto)) return false;

            bool success = true;

            // Validate
            success &= IsAliveInWorld;
            success &= IsExecutingPower == false;
            success &= throwableEntity.IsThrowableBy(this);
            success &= InInteractRange(throwableEntity, InteractionMethod.Throw);
            success &= CanTriggerPower(throwablePowerProto, null, PowerActivationSettingsFlags.None) == PowerUseResult.Success;

            // Cancel the throw power on the client to prevent it from getting stuck
            if (success == false)
                SendActivatePowerFailedMessage(throwablePowerProtoRef, PowerUseResult.GenericError);
            
            return success;
        }

        private int GetThrowability()
        {
            using var evalContextHandle = EvalContextDataPool.Get(out EvalContextData evalContext);
            evalContext.SetReadOnlyVar_PropertyCollectionPtr(EvalContext.Default, Properties);
            evalContext.SetReadOnlyVar_ProtoRefVectorPtr(EvalContext.Var1, Keywords);

            return Eval.RunInt(GameDatabase.AdvancementGlobalsPrototype.AvatarThrowabilityEval, evalContext);
        }

        private bool FixupPendingActivateSettings(Power power, ref PowerActivationSettings settings)
        {
            settings.TargetEntityId = _pendingAction.TargetId;
            settings.TargetPosition = _pendingAction.TargetPosition;
            settings.UserPosition = RegionLocation.Position;
            settings.PowerRandomSeed = Game.Random.Next(1, 10000);

            if (power.Prototype is MovementPowerPrototype movementPowerProto)
            {
                WorldEntity target = Game.EntityManager.GetEntity<WorldEntity>(settings.TargetEntityId);
                if (target == null)
                    settings.TargetPosition += RegionLocation.Position;
                else
                    settings.TargetPosition = target.RegionLocation.Position;
            }

            if (power.IsInRange(settings.TargetPosition, RangeCheckType.Activation) == false)
            {
                PowerPrototype powerProto = power.Prototype;
                if (!Verify.IsNotNull(powerProto)) return false;

                if (powerProto.WhenOutOfRange == WhenOutOfRangeType.ActivateInDirection ||
                    (powerProto.WhenOutOfRange == WhenOutOfRangeType.MoveIfTargetingMOB && settings.TargetEntityId == InvalidId))
                {
                    Vector3 userPosition = RegionLocation.Position;
                    Vector3 direction = Vector3.SafeNormalize(settings.TargetPosition - userPosition);
                    settings.TargetPosition = userPosition + (direction * power.GetRange());
                }
            }

            return true;
        }

        private bool DelayActivatePower(PrototypeId powerProtoRef, TimeSpan delay, ulong targetId, Vector3 targetPosition, ulong sourceItemId)
        {
            if (_pendingAction.SetData(PendingActionState.DelayedPowerActivate, powerProtoRef, targetId, targetPosition, sourceItemId) == false)
                return false;

            EventScheduler scheduler = Game.GameEventScheduler;

            if (_delayedPowerActivationEvent.IsValid)
                scheduler.CancelEvent(_delayedPowerActivationEvent);

            ScheduleEntityEvent(_delayedPowerActivationEvent, delay);

            return true;
        }

        private bool DelayedPowerActivation()
        {
            if (IsInPendingActionState(PendingActionState.DelayedPowerActivate) == false)
                return false;

            ulong targetId = _pendingAction.TargetId;
            Vector3 targetPosition = _pendingAction.TargetPosition;
            ulong sourceItemId = _pendingAction.SourceItemId;
            Power power = GetPower(_pendingAction.PowerProtoRef);

            CancelPendingAction();

            if (power == null)
                return false;

            if (CanActivatePower(power, targetId, targetPosition, PowerActivationSettingsFlags.None, sourceItemId) != PowerUseResult.Success)
                return false;

            PowerActivationSettings settings = new(targetId, targetPosition, RegionLocation.Position);
            settings.ItemSourceId = sourceItemId;

            ActivatePower(power.PrototypeDataRef, ref settings);

            return true;
        }

        private bool SendActivatePowerFailedMessage(PrototypeId powerProtoRef, PowerUseResult result)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
            {
                NetMessageActivatePowerFailed activatePowerFailedMessage = NetMessageActivatePowerFailed.CreateBuilder()
                    .SetAvatarIndex(0)  // TODO: Console couch co-op
                    .SetPowerPrototypeId((ulong)powerProtoRef)
                    .SetReason((uint)result)
                    .Build();

                player.SendMessage(activatePowerFailedMessage);
            }

            return true;
        }

        private void ScheduleStatsPowerRefresh()
        {
            EventScheduler scheduler = Game.GameEventScheduler;
            scheduler.CancelEvent(_refreshStatsPowerEvent);
            ScheduleEntityEvent(_refreshStatsPowerEvent, TimeSpan.Zero);
        }

        private bool RefreshStatsPower()
        {
            if (IsInWorld == false)
                return false;

            Power statsPower = GetPower(AvatarPrototype.StatsPower);
            if (!Verify.IsNotNull(statsPower)) return false;

            // Reactivate the stats power to force it to recalculate the condition it applies
            statsPower.EndPower(EndPowerFlags.ExplicitCancel | EndPowerFlags.Force);

            Vector3 position = RegionLocation.Position;
            PowerActivationSettings settings = new(Id, position, position);
            ActivatePower(statsPower, ref settings);

            return true;
        }

        #endregion

        #region Power Ranks

        public InteractionValidateResult CanUpgradeUltimate()
        {
            PrototypeId ultimateRef = UltimatePowerRef;
            if (!Verify.IsTrue(ultimateRef != PrototypeId.Invalid)) return InteractionValidateResult.UnknownFailure;
            
            GetPowerProgressionInfo(ultimateRef, out PowerProgressionInfo powerInfo);
            int powerSpec = GetPowerSpecIndexActive();

            int rankMax = GetMaxPossibleRankForPowerAtCurrentLevel(ref powerInfo, powerSpec);
            if (rankMax < 0)
                return InteractionValidateResult.AvatarUltimateNotUnlocked;

            int rankBase = ComputePowerRankBase(ref powerInfo, powerSpec);
            if (rankBase >= rankMax)
                return InteractionValidateResult.AvatarUltimateAlreadyMaxedOut;

            return InteractionValidateResult.Success;
        }

        protected override int ComputePowerRankBase(ref PowerProgressionInfo powerInfo, int powerSpecIndexActive, bool includePending = false)
        {
            // Check avatar-specific overrides
            if (powerInfo.IsInPowerProgression == false)
            {
                // Mapped powers
                PrototypeId originalPowerProtoRef = GetOriginalPowerFromMappedPower(powerInfo.PowerRef);
                if (originalPowerProtoRef != PrototypeId.Invalid)
                    return GetPowerRank(originalPowerProtoRef);

                // Transform powers
                AvatarPrototype avatarProto = AvatarPrototype;
                if (!Verify.IsNotNull(avatarProto)) return 0;

                TransformModePrototype transformModeProto = avatarProto.FindTransformModeThatAssignsPower(powerInfo.PowerRef);
                if (transformModeProto != null && transformModeProto.UseRankOfPower != PrototypeId.Invalid)
                    return GetPowerRank(transformModeProto.UseRankOfPower);
            }
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            else
            {
    #if GAME_VERSION_1_53
                if (powerInfo.PassesCostumeRequirement(GetCurrentCostumePrototypeRef()) == false)
                    return PowerProgressionInfo.RankLocked;

                if (powerInfo.IsOmegaTrait() && (IsOmegaPrestigeEnabled() == false || OmegaPrestigeLevel <= 0))
                    return PowerProgressionInfo.RankLocked;
    #endif
                // 1.48 doesn't seem to be doing anything specialization power specific in Avatar::CalcPowerRankBase()
                if (powerInfo.IsTalent)
                {
                    if (powerInfo.GetRequiredLevel() > CharacterLevel)
                        return PowerProgressionInfo.RankLocked;

                    return IsTalentPowerEnabledForSpec(powerInfo.PowerRef, powerSpecIndexActive) ? 1 : 0;
                }
            }
#endif

            // Fall back to base implementation if we didn't find any avatar-specific overrides 
            return base.ComputePowerRankBase(ref powerInfo, powerSpecIndexActive);
        }

        protected override bool UpdatePowerRank(ref PowerProgressionInfo powerInfo, bool forceUnassign)
        {
            PowerPrototype powerProto = powerInfo.PowerPrototype;
            if (!Verify.IsNotNull(powerProto)) return false;

            if (powerProto.Activation == PowerActivationType.Passive && IsPowerAllowedInCurrentTransformMode(powerInfo.PowerRef) == false)
                return false;

            if (base.UpdatePowerRank(ref powerInfo, forceUnassign) == false)
                return false;

            // Update mapped power if needed
            PrototypeId mappedPowerRef = powerInfo.MappedPowerRef;
            if (mappedPowerRef != PrototypeId.Invalid)
            {
                if (!Verify.IsTrue(mappedPowerRef != powerInfo.PowerRef, $"Recursion detected for mapped power {mappedPowerRef.GetName()}"))
                    return false;

                PowerProgressionInfo mappedPowerInfo = new();
                mappedPowerInfo.InitNonProgressionPower(mappedPowerRef);
                UpdatePowerRank(ref mappedPowerInfo, forceUnassign);
            }

            // Fire scoring events
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            int powerRank = GetPowerRank(powerProto.DataRef);

            player.OnScoringEvent(new(ScoringEventType.PowerRank, powerProto, powerRank));

            if (powerProto.IsUltimate)
                player.OnScoringEvent(new(ScoringEventType.PowerRankUltimate, powerRank));

            return true;
        }


        #endregion

        #region Power Progression

        public override int GetLatestPowerProgressionVersion()
        {
            if (AvatarPrototype == null) return 0;
            return AvatarPrototype.PowerProgressionVersion;
        }

        public override bool HasPowerInPowerProgression(PrototypeId powerRef)
        {
            if (GameDataTables.Instance.PowerOwnerTable.GetPowerProgressionEntry(PrototypeDataRef, powerRef) != null)
                return true;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (GameDataTables.Instance.PowerOwnerTable.GetTalentEntry(PrototypeDataRef, powerRef) != null)
                return true;
#endif

            return false;
        }

        public override bool GetPowerProgressionInfo(PrototypeId powerProtoRef, out PowerProgressionInfo powerInfo)
        {
            powerInfo = new();

            if (!Verify.IsTrue(powerProtoRef != PrototypeId.Invalid)) return false;

            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            PrototypeId progressionInfoPower = powerProtoRef;
            PrototypeId mappedPowerRef;

            // Check if this is a mapped power
            PrototypeId originalPowerRef = GetOriginalPowerFromMappedPower(powerProtoRef);
            if (originalPowerRef != PrototypeId.Invalid)
            {
                mappedPowerRef = powerProtoRef;
                progressionInfoPower = originalPowerRef;
            }
            else
            {
                mappedPowerRef = GetMappedPowerFromOriginalPower(powerProtoRef);
            }

            PowerOwnerTable powerOwnerTable = GameDataTables.Instance.PowerOwnerTable;

            // Initialize info
            // Case 1 - Progression Power
            PowerProgressionEntryPrototype powerProgressionEntry = powerOwnerTable.GetPowerProgressionEntry(avatarProto.DataRef, progressionInfoPower);
            if (powerProgressionEntry != null)
            {
                PrototypeId powerTabRef = powerOwnerTable.GetPowerProgressionTab(avatarProto.DataRef, progressionInfoPower);
                if (!Verify.IsTrue(powerTabRef != PrototypeId.Invalid)) return false;

                powerInfo.InitForAvatar(powerProgressionEntry, mappedPowerRef, powerTabRef);
                return powerInfo.IsValid;
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            // Case 2 - Talent
            // 1.48 doesn't have anything for specialization powers specifically here.
            var talentEntryPair = powerOwnerTable.GetTalentEntryPair(avatarProto.DataRef, progressionInfoPower);
            var talentGroupPair = powerOwnerTable.GetTalentGroupPair(avatarProto.DataRef, progressionInfoPower);
            if (talentEntryPair.Item1 != null && talentGroupPair.Item1 != null)
            {
                powerInfo.InitForAvatar(talentEntryPair.Item1, talentGroupPair.Item1, talentEntryPair.Item2, talentGroupPair.Item2);
                return powerInfo.IsValid;
            }
#endif

            // Case 3 - Non-Progression Power
            powerInfo.InitNonProgressionPower(powerProtoRef);
            return powerInfo.IsValid;
        }

        public override bool GetPowerProgressionInfos(List<PowerProgressionInfo> powerInfoList)
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            if (avatarProto.PowerProgressionTables.HasValue())
            {
                foreach (PowerProgressionTablePrototype powerProgTableProto in avatarProto.PowerProgressionTables)
                {
                    if (powerProgTableProto.PowerProgressionEntries.IsNullOrEmpty())
                        continue;

                    foreach (PowerProgressionEntryPrototype powerProgEntry in powerProgTableProto.PowerProgressionEntries)
                    {
                        AbilityAssignmentPrototype abilityAssignmentProto = powerProgEntry.PowerAssignment;
                        if (!Verify.IsNotNull(abilityAssignmentProto))
                            continue;

                        PrototypeId mappedPowerRef = GetMappedPowerFromOriginalPower(abilityAssignmentProto.Ability);

                        PowerProgressionInfo powerInfo = new();
                        powerInfo.InitForAvatar(powerProgEntry, mappedPowerRef, powerProgTableProto.PowerProgTableTabRef);
                        powerInfoList.Add(powerInfo);
                    }
                }
            }

            return true;
        }

        #endregion

        #region Multi-Spec

        public override int GetPowerSpecIndexUnlocked()
        {
            Player player = GetOwnerOfType<Player>();
            if (player == null)
                return 0;

            return player.PowerSpecIndexUnlocked;
        }

        public bool SetActivePowerSpec(int newSpecIndex)
        {
            if (!Verify.IsTrue(newSpecIndex >= 0)) return false;

            int currentSpecIndex = GetPowerSpecIndexActive();
            if (newSpecIndex == currentSpecIndex)
                return true;

            if (newSpecIndex > GetPowerSpecIndexUnlocked())
                return false;

            if (Properties.HasProperty(PropertyEnum.IsInCombat))
                return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            using var talentPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> talentPowers);
            GetTalentPowersForSpec(currentSpecIndex, talentPowers);

            foreach (PrototypeId talentPowerRef in talentPowers)
                UnassignTalentPower(talentPowerRef, currentSpecIndex, true);
#else
            using var specializationPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> specializationPowers);
            GetSpecializationPowersForSpec(currentSpecIndex, specializationPowers);

            foreach (PrototypeId specializationPowerRef in specializationPowers)
                UnassignSpecializationPower(specializationPowerRef, currentSpecIndex, true);
#endif

            // Clear mapped powers
            if (CanStealPowers() == false)
                UnassignAllMappedPowers();

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (IsInWorld)
                UnequipPowersForCurrentSpec();
#endif

            // Change spec
            Properties[PropertyEnum.PowerSpecIndexActive] = newSpecIndex;

            // Refresh powers
            if (IsInWorld)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                UpdateTalentPowers();
#else
                UpdateSpecializationPowers();
#endif
                UpdatePowerProgressionPowers(true);
            }

            // The client calls Refresh/Select when it handles the change in PowerSpecIndexActive
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            RefreshAbilityKeyMapping(false);
#else
            SelectAbilityKeyMapping(0, false);
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (IsInWorld)
                EquipPowersForCurrentSpec();
#endif

            return false;
        }

        public override bool RespecPowerSpec(int specIndex, PowersRespecReason reason, bool skipValidation = false, PrototypeId powerProtoRef = PrototypeId.Invalid)
        {
            // Schedule deferred removal of mapped powers after respec finishes doing its thing
            Game.GameEventScheduler.CancelEvent(_unassignMappedPowersForRespec);
            ScheduleEntityEvent(_unassignMappedPowersForRespec, TimeSpan.FromMilliseconds(500));

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            using var talentPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> talentPowers);
            GetTalentPowersForSpec(specIndex, talentPowers);

            foreach (PrototypeId talentPowerRef in talentPowers)
                UnassignTalentPower(talentPowerRef, specIndex);

            if (talentPowers.Count > 0)
            {
                // Set the new respec
                if (powerProtoRef == PrototypeId.Invalid)
                    powerProtoRef = GameDatabase.GlobalsPrototype.PowerPrototype;

                Properties[PropertyEnum.PowersRespecResult, specIndex, (int)reason, powerProtoRef] = true;
                return true;
            }
#else
            using var specializationPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> specializationPowers);
            GetSpecializationPowersForSpec(specIndex, specializationPowers);

            foreach (PrototypeId specializationPowerRef in specializationPowers)
                UnassignSpecializationPower(specializationPowerRef, specIndex);
#endif

            if (base.RespecPowerSpec(specIndex, reason, skipValidation, powerProtoRef) == false)
                return false;

#if GAME_VERSION_1_48
            if (IsInWorld)
                CleanUpAbilityKeyMappingsAfterRespec();
#endif

            return true;
        }

        #endregion

        #region Specialization Powers / Talents

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public void GetTalentPowersForSpec(int specIndex, List<PrototypeId> talentPowers)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarSpecializationPower, specIndex))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId talentPowerRef);
                talentPowers.Add(talentPowerRef);
            }
        }
#else
        public void GetSpecializationPowersForSpec(int specIndex, List<PrototypeId> specializationPowers)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarSpecializationPower, specIndex))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId specializationPowerRef);
                specializationPowers.Add(specializationPowerRef);
            }
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool IsTalentPowerEnabledForSpec(PrototypeId talentPowerRef, int specIndex)
        {
            return Properties[PropertyEnum.AvatarSpecializationPower, specIndex, talentPowerRef];
        }
#else
        public bool IsSpecializationPowerEnabledForSpec(PrototypeId specializationPowerRef, int specIndex)
        {
            return Properties[PropertyEnum.AvatarSpecializationPower, specIndex, specializationPowerRef];
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool EnableTalentPower(PrototypeId talentPowerRef, int specIndex, bool enable)
        {
            if (!Verify.IsTrue(talentPowerRef != PrototypeId.Invalid)) return false;

            SpecializationPowerPrototype talentProto = talentPowerRef.As<SpecializationPowerPrototype>();
            if (!Verify.IsNotNull(talentProto)) return false;

            if (enable)
            {
                if (Game.CustomGameOptions.AllowSameGroupTalents == false)
                {
                    // Turn off mutually exclusive talents (belonging to the same group)
                    PowerOwnerTable powerOwnerTable = GameDataTables.Instance.PowerOwnerTable;

                    uint talentGroupIndex = powerOwnerTable.GetTalentGroupIndex(PrototypeDataRef, talentPowerRef);
                    if (!Verify.IsTrue(talentGroupIndex != TalentGroupIndexInvalid)) return false;

                    using var talentPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> talentPowers);
                    GetTalentPowersForSpec(specIndex, talentPowers);

                    foreach (PrototypeId talentPowerRefToCheck in talentPowers)
                    {
                        uint talentGroupIndexToCheck = powerOwnerTable.GetTalentGroupIndex(PrototypeDataRef, talentPowerRefToCheck);
                        if (talentGroupIndexToCheck == talentGroupIndex)
                            UnassignTalentPower(talentPowerRefToCheck, specIndex);
                    }
                }

                // Enable
                AssignTalentPower(talentPowerRef, specIndex);
            }
            else
            {
                // Disable
                UnassignTalentPower(talentPowerRef, specIndex);
            }

            return true;
        }
#else
        public bool EnableSpecializationPower(PrototypeId specializationPowerRef, int specIndex, bool enable)
        {
            if (!Verify.IsTrue(specializationPowerRef != PrototypeId.Invalid)) return false;

            SpecializationPowerPrototype specializationPowerProto = specializationPowerRef.As<SpecializationPowerPrototype>();
            if (!Verify.IsNotNull(specializationPowerProto)) return false;

            if (enable)
            {
                if (Game.CustomGameOptions.AllowSameGroupTalents == false)
                {
                    // Turn off mutually exclusive specialization powers (belonging to the same master power)
                    PrototypeId masterPowerRef = specializationPowerProto.MasterPower;

                    using var specializationPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> specializationPowers);
                    GetSpecializationPowersForSpec(specIndex, specializationPowers);

                    foreach (PrototypeId specializationPowerRefToCheck in specializationPowers)
                    {
                        SpecializationPowerPrototype specializationPowerProtoToCheck = specializationPowerRefToCheck.As<SpecializationPowerPrototype>();
                        if (!Verify.IsNotNull(specializationPowerProtoToCheck))
                            continue;

                        if (specializationPowerProtoToCheck.MasterPower == masterPowerRef)
                            UnassignSpecializationPower(specializationPowerRefToCheck, specIndex);
                    }
                }

                // Enable
                AssignSpecializationPower(specializationPowerRef, specIndex);
            }
            else
            {
                // Disable
                UnassignSpecializationPower(specializationPowerRef, specIndex);
            }

            return true;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public CanToggleTalentResult CanToggleTalentPower(PrototypeId talentPowerRef, int specIndex, bool enteringWorld, bool enable)
        {
            SpecializationPowerPrototype talentPowerProto = talentPowerRef.As<SpecializationPowerPrototype>();
            if (talentPowerProto == null)
                return CanToggleTalentResult.GenericError;

            // Skip combat check if this avatar is entering the world
            if (enteringWorld == false && Properties.HasProperty(PropertyEnum.IsInCombat))
                return CanToggleTalentResult.InCombat;

            int specIndexUnlocked = GetPowerSpecIndexUnlocked();
            if (!Verify.IsTrue(specIndex >= 0 && specIndex <= specIndexUnlocked)) return CanToggleTalentResult.GenericError;

            GetPowerProgressionInfo(talentPowerRef, out PowerProgressionInfo talentPowerInfo);

            if (CharacterLevel < talentPowerInfo.GetRequiredLevel())
                return CanToggleTalentResult.LevelRequirement;

            uint talentGroupIndex = GameDataTables.Instance.PowerOwnerTable.GetTalentGroupIndex(PrototypeDataRef, talentPowerRef);
            if (!Verify.IsTrue(talentGroupIndex != TalentGroupIndexInvalid, $"Talent missing its talent group index for some reason!\nTalent: {talentPowerProto}\nOwner: [{this}]\nenteringWorld: {enteringWorld}"))
                return CanToggleTalentResult.GenericError;

            // Skip eval check if this avatar is entering the world
            if (enable && enteringWorld == false && talentPowerProto.EvalCanEnable.HasValue())
            {
                foreach (EvalPrototype evalProto in talentPowerProto.EvalCanEnable)
                {
                    using var evalContextHandle = EvalContextDataPool.Get(out EvalContextData evalContext);
                    evalContext.SetReadOnlyVar_PropertyCollectionPtr(EvalContext.Default, null);
                    evalContext.SetReadOnlyVar_EntityPtr(EvalContext.Entity, this);
                    evalContext.SetReadOnlyVar_ConditionCollectionPtr(EvalContext.Var1, ConditionCollection);

                    if (Eval.RunBool(evalProto, evalContext) == false)
                        return CanToggleTalentResult.RestrictiveCondition;
                }
            }

            return CanToggleTalentResult.Success;
        }
#else
        public CanToggleSpecializationPowerResult CanToggleSpecializationPower(PrototypeId specializationPowerRef, int specIndex, bool enteringWorld, bool enable)
        {
            SpecializationPowerPrototype specializationPowerProto = specializationPowerRef.As<SpecializationPowerPrototype>();
            if (specializationPowerProto == null)
                return CanToggleSpecializationPowerResult.GenericError;

            // Skip combat check if this avatar is entering the world
            if (enteringWorld == false && Properties.HasProperty(PropertyEnum.IsInCombat))
                return CanToggleSpecializationPowerResult.InCombat;

            int specIndexUnlocked = GetPowerSpecIndexUnlocked();
            if (!Verify.IsTrue(specIndex >= 0 && specIndex <= specIndexUnlocked)) return CanToggleSpecializationPowerResult.GenericError;

            GetPowerProgressionInfo(specializationPowerRef, out PowerProgressionInfo specializationPowerInfo);

            if (CharacterLevel < specializationPowerInfo.GetRequiredLevel())
                return CanToggleSpecializationPowerResult.GenericError;

            if (!Verify.IsTrue(specializationPowerProto.MasterPower != PrototypeId.Invalid)) return CanToggleSpecializationPowerResult.GenericError;

            Power masterPower = GetPower(specializationPowerProto.MasterPower);
            if (masterPower == null || masterPower.Rank <= 0)
                return CanToggleSpecializationPowerResult.GenericError;

            // Skip eval check if this avatar is entering the world
            if (enable && enteringWorld == false && specializationPowerProto.EvalCanEnable.HasValue())
            {
                foreach (EvalPrototype evalProto in specializationPowerProto.EvalCanEnable)
                {
                    using var evalContextHandle = EvalContextDataPool.Get(out EvalContextData evalContext);
                    evalContext.SetReadOnlyVar_PropertyCollectionPtr(EvalContext.Default, null);
                    evalContext.SetReadOnlyVar_EntityPtr(EvalContext.Entity, this);
                    evalContext.SetReadOnlyVar_ConditionCollectionPtr(EvalContext.Var1, ConditionCollection);

                    if (Eval.RunBool(evalProto, evalContext) == false)
                        return CanToggleSpecializationPowerResult.RestrictiveCondition;
                }
            }

            return CanToggleSpecializationPowerResult.Success;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private bool AssignTalentPower(PrototypeId talentPowerRef, int specIndex)
        {
            if (!Verify.IsTrue(talentPowerRef != PrototypeId.Invalid)) return false;

            SpecializationPowerPrototype talentPowerProto = talentPowerRef.As<SpecializationPowerPrototype>();
            if (!Verify.IsNotNull(talentPowerProto)) return false;

            if (IsInWorld && specIndex == GetPowerSpecIndexActive())
            {
                // Assign the talent power if the spec is currently active
                // Talent powers always have a rank of 1
                PowerIndexProperties indexProps = new(1, CharacterLevel, CombatLevel);
                Power talentPower = AssignPower(talentPowerRef, indexProps);
                if (!Verify.IsNotNull(talentPower)) return false;

                talentPower.HandleTriggerPowerEventOnSpecializationPowerAssigned();
                RefreshDependentPassivePowers(talentPowerProto, 1);
            }

            Properties[PropertyEnum.AvatarSpecializationPower, specIndex, talentPowerRef] = true;
            return true;
        }
#else
        private bool AssignSpecializationPower(PrototypeId specializationPowerRef, int specIndex)
        {
            if (!Verify.IsTrue(specializationPowerRef != PrototypeId.Invalid)) return false;

            SpecializationPowerPrototype specializationPowerProto = specializationPowerRef.As<SpecializationPowerPrototype>();
            if (!Verify.IsNotNull(specializationPowerProto)) return false;

            if (IsInWorld && specIndex == GetPowerSpecIndexActive())
            {
                // Assign the specialization power if the spec is currently active
                // Specialization powers always have a rank of 1
                PowerIndexProperties indexProps = new(1, CharacterLevel, CombatLevel);
                Power specializationPower = AssignPower(specializationPowerRef, indexProps);
                if (!Verify.IsNotNull(specializationPower)) return false;

                specializationPower.HandleTriggerPowerEventOnSpecializationPowerAssigned();
                RefreshDependentPassivePowers(specializationPowerProto, 1);
            }

            Properties[PropertyEnum.AvatarSpecializationPower, specIndex, specializationPowerRef] = true;
            return true;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private bool UnassignTalentPower(PrototypeId talentPowerRef, int specIndex, bool isSwitchingSpec = false)
        {
            if (!Verify.IsTrue(talentPowerRef != PrototypeId.Invalid)) return false;

            Power talentPower = GetPower(talentPowerRef);
            if (talentPower != null && IsInWorld && specIndex == GetPowerSpecIndexActive())
            {
                // Unassign the talent power if the spec is currently active
                PowerPrototype talentPowerProto = talentPower.Prototype;
                if (!Verify.IsNotNull(talentPowerProto)) return false;

                if (!Verify.IsTrue(UnassignPower(talentPowerRef), $"Failed to unassign talent power {talentPowerProto} for owner [{this}]"))
                    return false;

                talentPower.HandleTriggerPowerEventOnSpecializationPowerUnassigned();
                RefreshDependentPassivePowers(talentPowerProto, 0);                
            }

            // Do not remove the property if we are simply switching specs
            if (isSwitchingSpec == false)
                Properties.RemoveProperty(new(PropertyEnum.AvatarSpecializationPower, specIndex, talentPowerRef));

            return true;
        }
#else
        private bool UnassignSpecializationPower(PrototypeId specializationPowerRef, int specIndex, bool isSwitchingSpec = false)
        {
            if (!Verify.IsTrue(specializationPowerRef != PrototypeId.Invalid)) return false;

            Power specializationPower = GetPower(specializationPowerRef);
            if (specializationPower != null && IsInWorld && specIndex == GetPowerSpecIndexActive())
            {
                // Unassign the specialization power if the spec is currently active
                PowerPrototype specializationPowerProto = specializationPower.Prototype;
                if (!Verify.IsNotNull(specializationPowerProto)) return false;

                if (!Verify.IsTrue(UnassignPower(specializationPowerRef), $"Failed to unassign specialization power {specializationPowerProto} for owner [{this}]"))
                    return false;

                specializationPower.HandleTriggerPowerEventOnSpecializationPowerUnassigned();
                RefreshDependentPassivePowers(specializationPowerProto, 0);
            }

            // Do not remove the property if we are simply switching specs
            if (isSwitchingSpec == false)
                Properties.RemoveProperty(new(PropertyEnum.AvatarSpecializationPower, specIndex, specializationPowerRef));

            return true;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private void UpdateTalentPowers()
        {
            int specIndex = GetPowerSpecIndexActive();

            using var talentPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> talentPowers);
            GetTalentPowersForSpec(specIndex, talentPowers);

            foreach (PrototypeId talentPowerRef in talentPowers)
            {
                bool enabled = Properties[PropertyEnum.AvatarSpecializationPower, specIndex, talentPowerRef];
                if (CanToggleTalentPower(talentPowerRef, specIndex, true, enabled) == CanToggleTalentResult.Success)
                {
                    if (GetPower(talentPowerRef) == null)
                        AssignTalentPower(talentPowerRef, specIndex);
                }
                else
                {
                    UnassignTalentPower(talentPowerRef, specIndex);
                }
            }
        }
#else
        private void UpdateSpecializationPowers()
        {
            int specIndex = GetPowerSpecIndexActive();

            using var specializationPowersHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> specializationPowers);
            GetSpecializationPowersForSpec(specIndex, specializationPowers);

            foreach (PrototypeId specializationPowerRef in specializationPowers)
            {
                bool enabled = Properties[PropertyEnum.AvatarSpecializationPower, specIndex, specializationPowerRef];
                if (CanToggleSpecializationPower(specializationPowerRef, specIndex, true, enabled) == CanToggleSpecializationPowerResult.Success)
                {
                    if (GetPower(specializationPowerRef) == null)
                        AssignSpecializationPower(specializationPowerRef, specIndex);
                }
                else
                {
                    UnassignSpecializationPower(specializationPowerRef, specIndex);
                }
            }
        }
#endif

        #endregion

        #region Mapped Powers (and Stolen Powers)

        public bool HasMappedPower(PrototypeId mappedPowerRef)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
            {
                if (kvp.Value == mappedPowerRef)
                    return true;
            }

            return false;
        }

        public PrototypeId GetOriginalPowerFromMappedPower(PrototypeId mappedPowerRef)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
            {
                if ((PrototypeId)kvp.Value != mappedPowerRef) continue;
                Property.FromParam(kvp.Key, 0, out PrototypeId originalPower);
                return originalPower;
            }

            return PrototypeId.Invalid;
        }

        public PrototypeId GetMappedPowerFromOriginalPower(PrototypeId originalPowerRef)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower, originalPowerRef))
            {
                PrototypeId mappedPowerRef = kvp.Value;
                Verify.IsTrue(mappedPowerRef != PrototypeId.Invalid);
                return mappedPowerRef;
            }

            return PrototypeId.Invalid;
        }

        public bool MapPower(PrototypeId originalPowerRef, PrototypeId mappedPowerRef)
        {
            if (!Verify.IsTrue(originalPowerRef != PrototypeId.Invalid)) return false;
            if (!Verify.IsTrue(mappedPowerRef != PrototypeId.Invalid)) return false;

            PowerPrototype mappedPowerProto = mappedPowerRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(mappedPowerProto)) return false;

            // Map
            Properties[PropertyEnum.AvatarMappedPower, originalPowerRef] = mappedPowerRef;

            // Refresh powers
            GetPowerProgressionInfo(originalPowerRef, out PowerProgressionInfo originalPowerInfo);
            if (UpdatePowerRank(ref originalPowerInfo, false) == false)
            {
                // If the original power's rank didn't change as a result of the update,
                // we need to update the mapped power's rank manually
                PowerProgressionInfo mappedPowerInfo = new();
                mappedPowerInfo.InitNonProgressionPower(mappedPowerRef);
                UpdatePowerRank(ref mappedPowerInfo, false);
            }

            // Replace the slotted original power if it was usable
            if (GetPowerRank(originalPowerRef) > 0)
            {
                using var slotListHandle = ListPool<AbilitySlot>.Get(out List<AbilitySlot> slotList);
                int specIndex = GetPowerSpecIndexActive();

                foreach (AbilityKeyMapping keyMapping in _abilityKeyMappings)
                {
                    if (keyMapping.PowerSpecIndex != specIndex)
                        continue;

                    keyMapping.GetActiveAbilitySlotsContainingProtoRef(originalPowerRef, slotList);
                    if (slotList.Count == 0)
                        continue;

                    foreach (AbilitySlot slot in slotList)
                    {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                        bool slotted = SlotAbility(mappedPowerRef, slot, true, true);
#else
                        bool slotted = SlotAbility(mappedPowerRef, keyMapping.KeyMappingIndex, slot, true, true);
#endif
                        Verify.IsTrue(slotted, $"Failed to slot mapped power {mappedPowerProto} in slot {slot} for avatar [{this}]");
                    }

                    slotList.Clear();
                }
            }

            return true;
        }

        public bool UnassignMappedPower(PrototypeId mappedPowerRef)
        {
            if (!Verify.IsTrue(mappedPowerRef != PrototypeId.Invalid)) return false;

            // Early return if this power is not mapped (valid result)
            PrototypeId originalPowerRef = GetOriginalPowerFromMappedPower(mappedPowerRef);
            if (originalPowerRef == PrototypeId.Invalid)
                return true;

            PowerPrototype originalPowerProto = originalPowerRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(originalPowerProto)) return false;

            // Restore the original power in key mappings
            using var slotListHandle = ListPool<AbilitySlot>.Get(out List<AbilitySlot> slotList);
            int specIndex = GetPowerSpecIndexActive();

            foreach (AbilityKeyMapping keyMapping in _abilityKeyMappings)
            {
                if (keyMapping.PowerSpecIndex != specIndex)
                    continue;

                keyMapping.GetActiveAbilitySlotsContainingProtoRef(mappedPowerRef, slotList);
                if (slotList.Count == 0)
                    continue;

                foreach (AbilitySlot slot in slotList)
                {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                    bool slotted = SlotAbility(originalPowerRef, slot, true, true);
#else
                    bool slotted = SlotAbility(originalPowerRef, keyMapping.KeyMappingIndex, slot, true, true);
#endif
                    Verify.IsTrue(slotted, $"Failed to slot original power {originalPowerProto} in slot {slot} for avatar [{this}]");
                }

                slotList.Clear();
            }

            // Unassign
            UnassignPower(mappedPowerRef);
            Properties.RemoveProperty(new(PropertyEnum.AvatarMappedPower, originalPowerRef));

            // Refresh the original power
            GetPowerProgressionInfo(originalPowerRef, out PowerProgressionInfo originalPowerInfo);
            UpdatePowerRank(ref originalPowerInfo, false);

            return true;
        }

        public void UnassignAllMappedPowers()
        {
            while (Properties.HasProperty(PropertyEnum.AvatarMappedPower))
            {
                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
                {
                    UnassignMappedPower(kvp.Value);
                    break;
                }
            }
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool IsStolenPowerAvailable(PrototypeId stolenPowerRef)
        {
            if (!Verify.IsTrue(stolenPowerRef != PrototypeId.Invalid)) return false;
            return Properties[PropertyEnum.StolenPowerAvailable, stolenPowerRef];
        }
#endif

        public bool CanAssignStolenPower(PrototypeId stolenPowerRefToAssign, PrototypeId currentStolenPowerRef)
        {
            if (!Verify.IsTrue(stolenPowerRefToAssign != PrototypeId.Invalid)) return false;

            PowerPrototype stolenPowerProto = stolenPowerRefToAssign.As<PowerPrototype>();
            if (!Verify.IsNotNull(stolenPowerProto)) return false;

            GlobalsPrototype globals = GameDatabase.GlobalsPrototype;
            if (globals.StolenPowerRestrictions.IsNullOrEmpty())
                return true;

            foreach (PrototypeId restrictionProtoRef in globals.StolenPowerRestrictions)
            {
                StolenPowerRestrictionPrototype restrictionProto = restrictionProtoRef.As<StolenPowerRestrictionPrototype>();
                if (!Verify.IsNotNull(restrictionProto))
                    continue;

                KeywordPrototype keywordProto = restrictionProto.RestrictionKeyword;

                if (keywordProto == null || restrictionProto.RestrictionKeywordCount <= 0)
                    continue;

                if (stolenPowerProto.HasKeyword(keywordProto) == false)
                    continue;

                int count = 0;
                bool hasMaxCount = false;
                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
                {
                    PowerPrototype mappedPowerProto = GameDatabase.GetPrototype<PowerPrototype>(kvp.Value);
                    if (!Verify.IsNotNull(mappedPowerProto))
                        continue;

                    if (mappedPowerProto.DataRef == currentStolenPowerRef)
                        continue;

                    if (mappedPowerProto.HasKeyword(keywordProto) == false)
                        continue;

                    count++;
                    if (count >= restrictionProto.RestrictionKeywordCount)
                    {
                        hasMaxCount = true;
                        break;
                    }
                }

                if (hasMaxCount == false)
                    continue;

                // Max count for this restriction reached, stolen power cannot be assigned

                // Notify the player about this
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                BannerMessagePrototype bannerMessageProto = restrictionProto.RestrictionBannerMessage.As<BannerMessagePrototype>();
                if (!Verify.IsNotNull(bannerMessageProto)) return false;

                player.SendBannerMessage(bannerMessageProto);

                return false;
            }

            return true;
        }

        public bool CanStealPowers()
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            return avatarProto.StealablePowersAllowed.HasValue();
        }

        private void UnassignMappedPowersForRespec()
        {
            // Rogue's mapped powers don't get reset on respec
            if (CanStealPowers() == false)
                return;

            // Key mappings should have already been cleaned up by respec, so just remove the powers
            using var mappedPowerListHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> mappedPowerList);
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
                mappedPowerList.Add(kvp.Value);

            foreach (PrototypeId mappedPowerRef in mappedPowerList)
                UnassignPower(mappedPowerRef);

            Properties.RemovePropertyRange(PropertyEnum.AvatarMappedPower);
        }

        #endregion

        #region Travel Powers

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public PrototypeId GetTravelPowerRef()
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return PrototypeId.Invalid;

            if (_travelPowerOverrideProtoRef != PrototypeId.Invalid)
                return _travelPowerOverrideProtoRef;

            return avatarProto.TravelPower;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public void SetTravelPowerOverride(PrototypeId travelPowerOverrideProtoRef)
        {
            // Called by mapped powers
            _travelPowerOverrideProtoRef = travelPowerOverrideProtoRef;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        /// <summary>
        /// Assigns or unassign the travel power for this <see cref="Avatar"/> based on character level.
        /// </summary>
        private bool UpdateTravelPower()
        {
            PrototypeId travelPowerRef = GetTravelPowerRef();
            if (travelPowerRef == PrototypeId.Invalid)
                return true;

            int characterLevel = CharacterLevel;
            if (characterLevel >= GameDatabase.AdvancementGlobalsPrototype.TravelPowerUnlockLevel)
            {
                if (GetPower(travelPowerRef) == null)
                {
                    PowerIndexProperties indexProps = new(1, characterLevel, CombatLevel);
                    AssignPower(travelPowerRef, indexProps);
                }
            }
            else
            {
                UnassignPower(travelPowerRef);
            }

            return true;
        }
#endif

        #endregion

        #region Transform Modes

        public bool ScheduleTransformModeChange(PrototypeId newTransformModeRef, PrototypeId oldTransformModeRef, TimeSpan delay = default)
        {
            EventScheduler scheduler = Game.GameEventScheduler;

            TransformModePrototype oldTransformModeProto = oldTransformModeRef.As<TransformModePrototype>();
            if (delay > TimeSpan.Zero && oldTransformModeProto != null)
            {
                // Schedule transform mode exit
                PowerPrototype exitPowerProto = oldTransformModeProto.ExitTransformModePower.As<PowerPrototype>();
                if (!Verify.IsNotNull(exitPowerProto)) return false;

                if (_transformModeExitPowerEvent.IsValid)
                {
                    scheduler.RescheduleEvent(_transformModeExitPowerEvent, delay);
                    _transformModeExitPowerEvent.Get().Initialize(this, oldTransformModeRef);
                }
                else
                {
                    ScheduleEntityEvent(_transformModeExitPowerEvent, delay, oldTransformModeRef);
                }
            }
            else
            {
                // Cancel exit
                scheduler.CancelEvent(_transformModeExitPowerEvent);

                // Schedule change
                if (_transformModeChangeEvent.IsValid)
                {
                    scheduler.RescheduleEvent(_transformModeChangeEvent, delay);
                    _transformModeChangeEvent.Get().Initialize(this, newTransformModeRef, oldTransformModeRef);
                }
                else
                {
                    ScheduleEntityEvent(_transformModeChangeEvent, delay, newTransformModeRef, oldTransformModeRef);
                }
            }

            return true;
        }

        public bool IsPowerAllowedInCurrentTransformMode(PrototypeId powerProtoRef)
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            return IsPowerAllowedInTransformMode(avatarProto, CurrentTransformMode, powerProtoRef);
        }

        public static bool IsPowerAllowedInTransformMode(AvatarPrototype avatarProto, PrototypeId transformModeRef, PrototypeId powerProtoRef)
        {
            PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(powerProto)) return false;

            if (Power.IsComboEffect(powerProto))
                return true;

            if (powerProto.UsableByAll)
                return true;

            if (powerProto.PowerCategory == PowerCategoryType.HiddenPassivePower)
                return true;

            if (powerProto.Activation == PowerActivationType.Passive && powerProto.HasKeyword(GameDatabase.KeywordGlobalsPrototype.TeamUpAwayPowerKeyword))
                return true;

            PrototypeId[] allowedPowers = avatarProto.GetAllowedPowersForTransformMode(transformModeRef);
            if (allowedPowers == null)
                return true;

            foreach (PrototypeId allowedPowerProtoRef in allowedPowers)
            {
                if (allowedPowerProtoRef == powerProtoRef)
                    return true;
            }

            return false;
        }

        private bool OnTransformModeChange(PrototypeId newTransformModeRef, PrototypeId oldTransformModeRef, bool enterWorld, TimeSpan remainingDuration = default)
        {
            if (!Verify.IsTrue(oldTransformModeRef != PrototypeId.Invalid || newTransformModeRef != PrototypeId.Invalid, "No transform mode specified!"))
                return false;

            if (!Verify.IsTrue(oldTransformModeRef == PrototypeId.Invalid || newTransformModeRef == PrototypeId.Invalid,
                $"Cannot go directly from one transform mode to another! oldTransformMode=[{oldTransformModeRef.GetName()}] newTransformMode=[{newTransformModeRef.GetName()}]"))
                return false;

            if (newTransformModeRef == PrototypeId.Invalid)
            {
                CurrentTransformMode = PrototypeId.Invalid;
                Properties.RemoveProperty(PropertyEnum.TransformMode);
                Properties.RemoveProperty(new(PropertyEnum.TransformModeStartTime, oldTransformModeRef));
            }
            else
            {
                TransformModePrototype newTransformModeProto = newTransformModeRef.As<TransformModePrototype>();
                if (!Verify.IsNotNull(newTransformModeProto)) return false;

                TimeSpan duration = remainingDuration > TimeSpan.Zero
                    ? remainingDuration
                    : newTransformModeProto.GetDuration(this);

                // Schedule exit if this is a finite duration transform mode
                if (duration > TimeSpan.Zero)
                    ScheduleTransformModeChange(oldTransformModeRef, newTransformModeRef, duration);

                Properties[PropertyEnum.TransformMode] = newTransformModeRef;
                if (enterWorld == false)
                    Properties[PropertyEnum.TransformModeStartTime, newTransformModeRef] = Game.CurrentTime;
            }

            // Assign or unassign transform mode powers
            if (newTransformModeRef != PrototypeId.Invalid)
                UpdateTransformModeDefaultEquippedAbilities(newTransformModeRef, true);
            else
                UpdateTransformModeDefaultEquippedAbilities(oldTransformModeRef, false);

            UpdateTransformModeAbilityKeyMapping(newTransformModeRef, oldTransformModeRef);

            UpdateTransformModeAllowedPowers(newTransformModeRef, oldTransformModeRef);

            if (_continuousPowerData.PowerProtoRef != PrototypeId.Invalid && GetPower(_continuousPowerData.PowerProtoRef) != null)
                ClearContinuousPower();

            return true;
        }

        private bool OnEnteredWorldSetTransformMode()
        {
            // Restore the previous transform mode (if any)
            CurrentTransformMode = Properties[PropertyEnum.TransformMode];

            if (CurrentTransformMode == PrototypeId.Invalid)
                return true;

            TransformModePrototype currentTransformModeProto = CurrentTransformMode.As<TransformModePrototype>();
            if (!Verify.IsNotNull(currentTransformModeProto)) return false;

            TimeSpan transformModeDuration = currentTransformModeProto.GetDuration(this);

            if (transformModeDuration == TimeSpan.Zero)
            {
                // TimeSpan.Zero indicates infinite duration
                OnTransformModeChange(CurrentTransformMode, PrototypeId.Invalid, true);
            }
            else
            {
                // Calculate remaining time
                TimeSpan transformModeStartTime = Properties[PropertyEnum.TransformModeStartTime, CurrentTransformMode];
                TimeSpan avatarLastActiveTime = Properties[PropertyEnum.AvatarLastActiveTime];
                TimeSpan elapsedDuration = Clock.Max(avatarLastActiveTime - transformModeStartTime, TimeSpan.Zero);

                // Turn it back on if there is still time, or turn it off
                if (elapsedDuration < transformModeDuration)
                    OnTransformModeChange(CurrentTransformMode, PrototypeId.Invalid, true, transformModeDuration - elapsedDuration);
                else
                    OnTransformModeChange(PrototypeId.Invalid, CurrentTransformMode, true);
            }

            return true;
        }

        private void DoTransformModeChangeCallback(PrototypeId newTransformModeRef, PrototypeId oldTransformModeRef)
        {
            CurrentTransformMode = newTransformModeRef;
            OnTransformModeChange(newTransformModeRef, oldTransformModeRef, false);
        }

        private bool DoTransformModeExitPowerCallback(PrototypeId fromTransformModeProtoRef)
        {
            if (!Verify.IsTrue(fromTransformModeProtoRef == CurrentTransformMode)) return false;
            if (!Verify.IsTrue(IsInWorld)) return false;

            TransformModePrototype currentTransformModeProto = CurrentTransformMode.As<TransformModePrototype>();
            if (!Verify.IsNotNull(currentTransformModeProto)) return false;
            if (!Verify.IsTrue(currentTransformModeProto.ExitTransformModePower != PrototypeId.Invalid)) return false;

            // Abort active powers
            ClearContinuousPower();
            CancelPendingAction();
            ActivePower?.EndPower(EndPowerFlags.ExplicitCancel | EndPowerFlags.Force);

            // Prepare exit power
            Vector3 position = RegionLocation.Position;
            PowerActivationSettings settings = new(Id, position, position);
            settings.TriggeringPowerRef = currentTransformModeProto.EnterTransformModePower;
            settings.FXRandomSeed = Game.Random.Next(1, 10000);

            Power exitTransformModePower = GetPower(currentTransformModeProto.ExitTransformModePower);
            if (Verify.IsNotNull(exitTransformModePower))
            {
                TimeSpan delay = exitTransformModePower.GetFullExecutionTime() + TimeSpan.FromMilliseconds(1);
                if (_transformModeChangeEvent.IsValid)
                {
                    Game.GameEventScheduler.RescheduleEvent(_transformModeChangeEvent, delay);
                    _transformModeChangeEvent.Get().Initialize(this, PrototypeId.Invalid, fromTransformModeProtoRef);
                }
                else
                {
                    ScheduleEntityEvent(_transformModeChangeEvent, delay, PrototypeId.Invalid, fromTransformModeProtoRef);
                }
            }

            // Activate exit power
            PowerUseResult result = ActivatePower(currentTransformModeProto.ExitTransformModePower, ref settings);
            Verify.IsTrue(result == PowerUseResult.Success, $"Failed to activate transform mode exit power for Avatar: [{this}]\nTransform mode: {currentTransformModeProto}");

            return true;
        }

        private bool UpdateTransformModeAbilityKeyMapping(PrototypeId newTransformModeRef, PrototypeId oldTransformModeRef)
        {
            TransformModePrototype newTransformModeProto = newTransformModeRef.As<TransformModePrototype>();
            TransformModePrototype oldTransformModeProto = oldTransformModeRef.As<TransformModePrototype>();

            if (!Verify.IsTrue(oldTransformModeProto != null || newTransformModeProto != null)) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (oldTransformModeProto?.PowersAreSlottable == false || newTransformModeProto?.PowersAreSlottable == false)
                RefreshAbilityKeyMapping(false);    // Swap to and from non-slottable transform mapping
            else if (newTransformModeProto?.PowersAreSlottable == true)
                RefreshAbilityKeyMapping(false);    // Swap to slottable transform mapping
            else if (newTransformModeProto == null && oldTransformModeProto?.PowersAreSlottable == true)
                RefreshAbilityKeyMapping(false);    // Swap back from slottable transform mapping
#else
            if (oldTransformModeProto?.PowersAreSlottable == false || newTransformModeProto?.PowersAreSlottable == false)
                SelectAbilityKeyMapping(_currentAbilityKeyMappingIndex, false);
            else if (newTransformModeProto?.PowersAreSlottable == true)
                SelectAbilityKeyMapping(SlottableTransformKeyMappingIndex, false);
            else if (newTransformModeProto == null && _currentAbilityKeyMappingIndex == SlottableTransformKeyMappingIndex)
                SelectAbilityKeyMapping(_preTransformAbilityKeyMappingIndex, false);
#endif

            return true;
        }

        private bool UpdateTransformModeDefaultEquippedAbilities(PrototypeId transformModeRef, bool isEntering)
        {
            TransformModePrototype transformModeProto = transformModeRef.As<TransformModePrototype>();
            if (!Verify.IsNotNull(transformModeProto)) return false;

            // Nothing to update
            if (transformModeProto.DefaultEquippedAbilities.IsNullOrEmpty())
                return true;

            PowerIndexProperties indexProps = new(0, CharacterLevel, CombatLevel);
            foreach (AbilityAssignmentPrototype abilityAssignment in transformModeProto.DefaultEquippedAbilities)
            {
                PrototypeId abilityProtoRef = abilityAssignment.Ability;

                if (abilityProtoRef == PrototypeId.Invalid)
                    continue;

                // Abilities can also refer to items
                PowerPrototype powerProto = abilityProtoRef.As<PowerPrototype>();
                if (powerProto == null)
                    continue;

                // Power progression powers are handled separately
                if (HasPowerInPowerProgression(abilityProtoRef))
                    continue;

                if (isEntering)
                {
                    if (HasPowerInPowerCollection(abilityProtoRef))
                        continue;

                    AssignPower(abilityProtoRef, indexProps);

                    PowerProgressionInfo powerInfo = new();
                    powerInfo.InitNonProgressionPower(abilityProtoRef);
                    UpdatePowerRank(ref powerInfo, false);
                }
                else
                {
                    UnassignPower(abilityProtoRef);
                }
            }

            return true;
        }

        private bool UpdateTransformModeAllowedPowers(PrototypeId newTransformModeRef, PrototypeId oldTransformModeRef)
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            // Look for powers that are not allowed in the new transform mode
            using var powerRemoveListHandle = ListPool<PrototypeId>.Get(out List<PrototypeId> powerRemoveList);
            
            // Power collection
            foreach (var kvp in PowerCollection)
            {
                Power power = kvp.Value.Power;
                if (!Verify.IsNotNull(power))
                    continue;

                PrototypeId powerProtoRef = power.PrototypeDataRef;

                bool isPassive = power.GetActivationType() == PowerActivationType.Passive;
                bool isToggledOn = power.IsToggledOn();

                if (isPassive || isToggledOn)
                {
                    if (IsPowerAllowedInCurrentTransformMode(powerProtoRef) == false)
                    {
                        if (isPassive)
                            powerRemoveList.Add(powerProtoRef);
                        else if (isToggledOn)
                            power.EndPower(EndPowerFlags.ExplicitCancel | EndPowerFlags.Unassign);
                    }
                }
                else if (power.IsActive && isPassive == false)
                {
                    power.EndPower(EndPowerFlags.ExplicitCancel | EndPowerFlags.Force);
                }
            }

            // Transform mode specific hidden passives (if we are exiting)
            TransformModePrototype oldTransformModeProto = oldTransformModeRef.As<TransformModePrototype>();
            if (oldTransformModeProto != null && oldTransformModeProto.HiddenPassivePowers.HasValue())
            {
                foreach (PrototypeId hiddenPassivePowerRef in oldTransformModeProto.HiddenPassivePowers)
                    powerRemoveList.Add(hiddenPassivePowerRef);
            }

            // Remove the powers we found
            while (powerRemoveList.Count > 0)
            {
                int index = powerRemoveList.Count - 1;
                PrototypeId powerProtoRef = powerRemoveList[index];
                powerRemoveList.RemoveAt(index);

                // Remove all copies of this power
                while (PowerCollection.GetPower(powerProtoRef) != null)
                    PowerCollection.UnassignPower(powerProtoRef);
            }

            // Assign newly allowed powers
            PrototypeId[] allowedPowers = avatarProto.GetAllowedPowersForTransformMode(newTransformModeRef);
            if (!Verify.IsTrue(allowedPowers.HasValue())) return false;

            int characterLevel = CharacterLevel;
            int combatLevel = CombatLevel;

            foreach (PrototypeId allowedPowerRef in allowedPowers)
            {
                PowerPrototype powerProto = allowedPowerRef.As<PowerPrototype>();
                if (!Verify.IsNotNull(powerProto))
                    continue;

                if (powerProto.PowerCategory != PowerCategoryType.NormalPower)
                    continue;

                if (powerProto.Activation != PowerActivationType.Passive && powerProto.UsableByAll == false)
                    continue;

                // Do not assign if it doesn't have a rank or it is already assigned
                int powerRank = GetPowerRank(allowedPowerRef);
                if (powerRank <= 0 || GetPower(allowedPowerRef) != null)
                    continue;

                PowerIndexProperties indexProps = new(powerRank, characterLevel, combatLevel);
                AssignPower(allowedPowerRef, indexProps);
            }

            // Assign transform mode specific hidden passives
            TransformModePrototype newTransformModeProto = newTransformModeRef.As<TransformModePrototype>();
            if (newTransformModeProto != null && newTransformModeProto.HiddenPassivePowers.HasValue())
            {
                PowerIndexProperties indexProps = new(0, characterLevel, combatLevel);

                foreach (PrototypeId hiddenPassivePowerRef in newTransformModeProto.HiddenPassivePowers)
                {
                    if (PowerCollection.GetPower(hiddenPassivePowerRef) != null)
                        continue;

                    PowerCollection.AssignPower(hiddenPassivePowerRef, indexProps);

                    PowerProgressionInfo powerInfo = new();
                    powerInfo.InitNonProgressionPower(hiddenPassivePowerRef);
                    UpdatePowerRank(ref powerInfo, false);
                }
            }

            return true;
        }

        #endregion

        #region Ability Slot Management

        public AbilitySlot GetPowerSlot(PrototypeId powerProtoRef)
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (!Verify.IsNotNull(keyMapping, $"No current keyMapping when calling GetPowerSlot [{powerProtoRef.GetName()}]"))
                return AbilitySlot.Invalid;

            using var abilitySlotListHandle = ListPool<AbilitySlot>.Get(out List<AbilitySlot> abilitySlotList);
            keyMapping.GetActiveAbilitySlotsContainingProtoRef(powerProtoRef, abilitySlotList);
            AbilitySlot result = abilitySlotList.Count > 0 ? abilitySlotList[0] : AbilitySlot.Invalid;

            return result;
        }

        public Power GetPowerInSlot(AbilitySlot slot)
        {
            // Merged with getPowerInSlot(), which is only needed for the client
            if (slot < 0 || _currentAbilityKeyMapping == null)
                return null;

            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;

            PrototypeId abilityProtoRef = keyMapping.GetAbilityInAbilitySlot(slot);
            if (abilityProtoRef == PrototypeId.Invalid)
                return null;

            Prototype abilityProto = abilityProtoRef.As<Prototype>();
            return abilityProto switch
            {
                PowerPrototype          => GetPower(abilityProtoRef),
                ItemPrototype itemProto => GetPower(itemProto.GetOnUsePower()),
                _ => null,
            };
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool HasPowerEquipped(PrototypeId powerProtoRef)
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (!Verify.IsNotNull(keyMapping, $"No current keyMapping when checking HasPowerEquipped [{powerProtoRef.GetName()}]"))
                return false;

            return keyMapping.ContainsAbilityInActiveSlot(powerProtoRef);
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool HasControlPowerEquipped()
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (keyMapping == null) return false;

            for (AbilitySlot slot = AbilitySlot.PrimaryAction; slot < AbilitySlot.NumActions; slot++)
            {
                Power power = GetPowerInSlot(slot);
                if (power != null && power.IsControlPower)
                    return true;
            }

            return false;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool SlotAbility(PrototypeId abilityProtoRef, AbilitySlot slot, bool skipEquipValidation, bool sendToClient)
#else
        public bool SlotAbility(PrototypeId abilityProtoRef, int keyMappingIndex, AbilitySlot slot, bool skipEquipValidation, bool sendToClient)
#endif
        {
            if (IsAbilityEquippableInSlot(abilityProtoRef, slot, skipEquipValidation) != AbilitySlotOpValidateResult.Valid)
                return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(GetPowerSpecIndexActive());
#else
            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(keyMappingIndex, GetPowerSpecIndexActive());
#endif
            if (!Verify.IsNotNull(keyMapping)) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            bool wasEquipped = HasPowerEquipped(abilityProtoRef);
#endif

            // Unslot the currently slotted ability if it's something else to trigger unequip
            PrototypeId slottedAbilityProtoRef = keyMapping.GetAbilityInAbilitySlot(slot);
            if (slottedAbilityProtoRef != PrototypeId.Invalid && slottedAbilityProtoRef != abilityProtoRef)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                if (!Verify.IsTrue(UnslotAbility(slot, false), $"Failed to unslot ability {abilityProtoRef.GetName()} in slot {slot}"))
                    return false;
#else
                if (!Verify.IsTrue(UnslotAbility(keyMappingIndex, slot, false), $"Failed to unslot ability {abilityProtoRef.GetName()} in slot {slot}"))
                    return false;
#endif
            }

            // Set
            keyMapping.SetAbilityInAbilitySlot(abilityProtoRef, slot);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (wasEquipped == false)
            {
                Power power = GetPower(abilityProtoRef);
                power?.OnEquipped();
            }
#endif

            // Notify the client if needed
            if (sendToClient)
            {
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
                {
                    player.SendMessage(NetMessageAbilitySlotToAbilityBarFromServer.CreateBuilder()
                        .SetAvatarId(Id)
                        .SetPrototypeRefId((ulong)abilityProtoRef)
                        .SetSlotNumber((uint)slot)
#if GAME_VERSION_1_48
                        .SetKeyMappingIndex((uint)keyMappingIndex)
#endif
                        .Build());
                }
            }

            return true;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool UnslotAbility(AbilitySlot slot, bool sendToClient)
#else
        public bool UnslotAbility(int keyMappingIndex, AbilitySlot slot, bool sendToClient)
#endif
        {
            if (!Verify.IsTrue(IsActiveAbilitySlot(slot))) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(GetPowerSpecIndexActive());
#else
            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(keyMappingIndex, GetPowerSpecIndexActive());
#endif
            if (!Verify.IsNotNull(keyMapping)) return false;

            PrototypeId abilityProtoRef = keyMapping.GetAbilityInAbilitySlot(slot);
            if (!Verify.IsTrue(abilityProtoRef != PrototypeId.Invalid)) return false;

            // Remove by assigning invalid id
            keyMapping.SetAbilityInAbilitySlot(PrototypeId.Invalid, slot);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (HasPowerEquipped(abilityProtoRef) == false)
            {
                Power power = GetPower(abilityProtoRef);
                power?.OnUnequipped();
            }
#endif

            // Notify the client if needed
            if (sendToClient)
            {
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
                {
                    player.SendMessage(NetMessageAbilityUnslotFromAbilityBarFromServer.CreateBuilder()
                        .SetAvatarId(Id)
#if GAME_VERSION_1_48
                        .SetKeyMappingIndex((uint)keyMappingIndex)
#endif
                        .SetSlotNumber((uint)slot)
                        .Build());
                }
            }

            return true;
        }

        public bool SwapAbilities(AbilitySlot slotA, AbilitySlot slotB, bool sendToClient)
        {
            // Check A to B
            if (ValidateAbilitySwap(slotA, slotB) != AbilitySlotOpValidateResult.Valid)
                return false;

            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (!Verify.IsNotNull(keyMapping)) return false;

            // Check B to A - this is allowed to be invalid, in which case we just discard B
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (ValidateAbilitySwap(slotB, slotA) != AbilitySlotOpValidateResult.Valid)
                UnslotAbility(slotB, false);
#else
            if (ValidateAbilitySwap(slotB, slotA) != AbilitySlotOpValidateResult.Valid)
                UnslotAbility(keyMapping.KeyMappingIndex, slotB, false);
#endif

            // Do the swap            
            PrototypeId abilityA = keyMapping.GetAbilityInAbilitySlot(slotA);
            PrototypeId abilityB = keyMapping.GetAbilityInAbilitySlot(slotB);
            keyMapping.SetAbilityInAbilitySlot(abilityB, slotA);
            keyMapping.SetAbilityInAbilitySlot(abilityA, slotB);

            // Notify the client if needed
            if (sendToClient)
            {
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
                {
                    player.SendMessage(NetMessageAbilitySwapInAbilityBarFromServer.CreateBuilder()
                        .SetAvatarId(Id)
                        .SetSlotNumberA((uint)slotA)
                        .SetSlotNumberB((uint)slotB)
                        .Build());
                }
            }

            return true;
        }

#if GAME_VERSION_1_48
        public AbilitySlotOpValidateResult IsAbilityEquippableInHotkeySlot(PrototypeId abilityProtoRef, AbilitySlot hotkeySlot, AbilitySlot destinationAbilitySlot)
        {
            if (!Verify.IsTrue(IsHotkeyAbilitySlot(hotkeySlot))) return AbilitySlotOpValidateResult.GenericError;

            return IsAbilityEquippableInSlot(abilityProtoRef, destinationAbilitySlot, false);
        }
#endif

#if GAME_VERSION_1_48
        public bool SlotHotkey(PrototypeId abilityProtoRef, int keyMappingIndex, AbilitySlot hotkeySlot, AbilitySlot destinationAbilitySlot, bool sendToClient)
        {
            if (IsAbilityEquippableInHotkeySlot(abilityProtoRef, hotkeySlot, destinationAbilitySlot) != AbilitySlotOpValidateResult.Valid)
                return false;

            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(keyMappingIndex, GetPowerSpecIndexActive());
            if (!Verify.IsNotNull(keyMapping)) return false;

            keyMapping.SetAbilityInHotkeySlot(abilityProtoRef, hotkeySlot, destinationAbilitySlot);

            // Notify the client if needed
            if (sendToClient)
            {
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
                {
                    player.SendMessage(NetMessageAssignHotkeyFromServer.CreateBuilder()
                        .SetAvatarId(Id)
                        .SetPrototypeRefId((ulong)abilityProtoRef)
                        .SetKeyMappingIndex((uint)keyMappingIndex)
                        .SetSlotNumber((uint)hotkeySlot)
                        .SetDestinationSlotNumber((uint)destinationAbilitySlot)
                        .Build());
                }
            }

            return true;
        }
#endif

#if GAME_VERSION_1_48
        public bool UnslotHotkey(int keyMappingIndex, AbilitySlot hotkeySlot, bool sendToClient)
        {
            AbilityKeyMapping keyMapping = GetAbilityKeyMappingIgnoreTransient(keyMappingIndex, GetPowerSpecIndexActive());
            if (!Verify.IsNotNull(keyMapping)) return false;

            PrototypeId abilityProtoRef = keyMapping.GetAbilityInHotkeySlot(hotkeySlot);
            if (!Verify.IsTrue(abilityProtoRef != PrototypeId.Invalid)) return false;

            keyMapping.SetAbilityInHotkeySlot(PrototypeId.Invalid, hotkeySlot, AbilitySlot.Invalid);

            // Notify the client if needed
            if (sendToClient)
            {
                Player player = GetOwnerOfType<Player>();
                if (!Verify.IsNotNull(player)) return false;

                if (player.InterestedInEntity(this, AOINetworkPolicyValues.AOIChannelOwner))
                {
                    player.SendMessage(NetMessageUnassignHotkeyFromServer.CreateBuilder()
                        .SetAvatarId(Id)
                        .SetKeyMappingIndex((uint)keyMappingIndex)
                        .SetSlotNumber((uint)hotkeySlot)
                        .Build());
                }
            }

            return true;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool RefreshAbilityKeyMapping(bool sendToClient)
        {
            // NOTE: The server has nothing to send to client here, but we are keeping the bool arg for now to keep the API the same as the client

            _currentAbilityKeyMapping = GetOrCreateAbilityKeyMapping(GetPowerSpecIndexActive(), CurrentTransformMode);
            if (!Verify.IsNotNull(_currentAbilityKeyMapping)) return false;

            _currentAbilityKeyMapping.InitDedicatedAbilitySlots(this);

            return true;
        }
#else
        public bool SelectAbilityKeyMapping(int keyMappingIndex, bool sendToClient)
        {
            // NOTE: The server has nothing to send to client here, but we are keeping the bool arg for now to keep the API the same as the client

            if (!Verify.IsTrue(keyMappingIndex >= 0 && keyMappingIndex < NumAbilityKeyMappings)) return false;

            _currentAbilityKeyMapping = GetOrCreateAbilityKeyMapping(keyMappingIndex, GetPowerSpecIndexActive(), CurrentTransformMode);
            if (!Verify.IsNotNull(_currentAbilityKeyMapping)) return false;

            _currentAbilityKeyMapping.InitDedicatedAbilitySlots(this);

            _currentAbilityKeyMappingIndex = keyMappingIndex;

            return true;
        }
#endif

        private void InitAbilityKeyMappings()
        {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            RefreshAbilityKeyMapping(false);
#else
            SelectAbilityKeyMapping(_currentAbilityKeyMappingIndex, false);
#endif
            CleanUpAbilityKeyMappingsAfterRespec();
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        /// <summary>
        /// Automatically slots powers for level up.
        /// </summary>
        private void AutoSlotPowers()
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (keyMapping == null)
                return;

            // Slot ALL default abilities, including those that have already been unlocked.
            // This is dumb, but we have to do this to avoid desync with the client. Also
            // because this is probably happening in combat and the 1.52 client is stupid,
            // we can't do the full SlotAbility() call here that does validation and events.
            // See CAvatar::autoSlotPowers() for reference.
            using var hotkeyDataListHandle = ListPool<HotkeyData>.Get(out List<HotkeyData> hotkeyDataList);
            if (keyMapping.GetDefaultAbilities(hotkeyDataList, this))
            {
                foreach (HotkeyData hotkeyData in hotkeyDataList)
                    keyMapping.SetAbilityInAbilitySlot(hotkeyData.AbilityProtoRef, hotkeyData.AbilitySlot);
            }
        }
#endif

        private bool CleanUpAbilityKeyMappingsAfterRespec()
        {
            if (!Verify.IsTrue(IsInWorld)) return false;

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.PowersRespecResult))
            {
                Property.FromParam(kvp.Key, 0, out int specIndex);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                Property.FromParam(kvp.Key, 1, out int reasonValue);

                // Do not reset key mappings for player requested respecs
                if ((PowersRespecReason)reasonValue == PowersRespecReason.PlayerRequest)
                    continue;
#endif

                foreach (AbilityKeyMapping keyMapping in _abilityKeyMappings)
                {
                    if (keyMapping.PowerSpecIndex != specIndex)
                        continue;

                    keyMapping.CleanUpAfterRespec(this);
                }
            }

            return true;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private void UnequipPowersForCurrentSpec()
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (keyMapping == null) return;

            for (AbilitySlot slot = AbilitySlot.PrimaryAction; slot < AbilitySlot.NumActions; slot++)
            {
                Power power = GetPowerInSlot(slot);
                power?.OnUnequipped();
            }
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private void EquipPowersForCurrentSpec()
        {
            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (keyMapping == null) return;

            for (AbilitySlot slot = AbilitySlot.PrimaryAction; slot < AbilitySlot.NumActions; slot++)
            {
                Power power = GetPowerInSlot(slot);
                power?.OnEquipped();
            }
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private AbilityKeyMapping GetOrCreateAbilityKeyMapping(int powerSpecIndex, PrototypeId transformModeProtoRef)
#else
        private AbilityKeyMapping GetOrCreateAbilityKeyMapping(int keyMappingIndex, int powerSpecIndex, PrototypeId transformModeProtoRef)
#endif
        {
            AbilityKeyMapping keyMapping = null;

#if GAME_VERSION_1_48
            if (!Verify.IsTrue(keyMappingIndex >= 0 && keyMappingIndex < NumAbilityKeyMappings)) return null;
#endif
            if (!Verify.IsTrue(powerSpecIndex >= 0 && powerSpecIndex <= GetPowerSpecIndexUnlocked())) return null;

            TransformModePrototype transformModeProto = transformModeProtoRef.As<TransformModePrototype>();
            if (transformModeProto != null && transformModeProto.PowersAreSlottable == false)
            {
                // Fixed key mappings for transform modes

                // Transient ability key mappings are stored in a fixed array with a length of 1 in the client.
                // Not sure if there were more of them in older versions, so for now I'm keeping it the same.
                // Initializing this collection on demand to avoid allocations for avatars with no transform modes
                // (the vast majority of them).
                _transientAbilityKeyMappings ??= new(MaxNumTransientAbilityKeyMappings);

                foreach (AbilityKeyMapping transientKeyMapping in _transientAbilityKeyMappings)
                {
                    if (transientKeyMapping?.AssociatedTransformMode == transformModeProtoRef)
                    {
                        keyMapping = transientKeyMapping;
                        break;
                    }
                }

                if (keyMapping == null)
                {
                    if (!Verify.IsTrue(_transientAbilityKeyMappings.Count < MaxNumTransientAbilityKeyMappings)) return null;

                    keyMapping = new();
                    _transientAbilityKeyMappings.Add(keyMapping);

                    keyMapping.AssociatedTransformMode = transformModeProtoRef;
                    keyMapping.SlotDefaultAbilitiesForTransformMode(transformModeProto);

                    keyMapping.PowerSpecIndex = powerSpecIndex;
                    keyMapping.ShouldPersist = false;       // Will be flagged to persist if anything gets changed
                }
            }
            else
            {
                // Normal key mapping and transform modes with swappable slots
                foreach (AbilityKeyMapping keyMappingToCheck in _abilityKeyMappings)
                {
#if GAME_VERSION_1_48
                    if (keyMappingToCheck.KeyMappingIndex != keyMappingIndex)
                        continue;
#endif

                    if (keyMappingToCheck.PowerSpecIndex != powerSpecIndex)
                        continue;

                    keyMapping = keyMappingToCheck;
                    break;
                }

                if (keyMapping == null)
                {
                    keyMapping = new();
                    _abilityKeyMappings.Add(keyMapping);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                    // AssociatedTransformMode doesn't seem to be getting used here, is this correct?
                    if (transformModeProto != null && transformModeProto.PowersAreSlottable)
                        keyMapping.SlotDefaultAbilitiesForTransformMode(transformModeProto);
                    else
                        keyMapping.SlotDefaultAbilities(this);
#else
                    if (transformModeProto != null && keyMappingIndex == SlottableTransformKeyMappingIndex)
                        keyMapping.SlotDefaultAbilitiesForTransformMode(transformModeProto);
                    else if (keyMappingIndex == 0)
                        keyMapping.SlotDefaultAbilities(AvatarPrototype, false);
#endif


#if GAME_VERSION_1_48
                    keyMapping.KeyMappingIndex = keyMappingIndex;
#endif
                    keyMapping.PowerSpecIndex = powerSpecIndex;
                    keyMapping.ShouldPersist = false;       // Will be flagged to persist if anything gets changed
                }
            }

            return keyMapping;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private AbilityKeyMapping GetAbilityKeyMappingIgnoreTransient(int powerSpecIndex)
        {
            return GetOrCreateAbilityKeyMapping(powerSpecIndex, PrototypeId.Invalid);
        }
#else
        private AbilityKeyMapping GetAbilityKeyMappingIgnoreTransient(int keyMappingIndex, int powerSpecIndex)
        {
            return GetOrCreateAbilityKeyMapping(keyMappingIndex, powerSpecIndex, PrototypeId.Invalid);
        }
#endif

        private AbilitySlotOpValidateResult IsAbilityEquippableInSlot(PrototypeId abilityProtoRef, AbilitySlot slot, bool skipEquipValidation)
        {
            if (!Verify.IsTrue(IsActiveAbilitySlot(slot))) return AbilitySlotOpValidateResult.GenericError;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (Properties.HasProperty(PropertyEnum.IsInCombat))
            {
                // Only mapped powers are allowed to be equipped in combat
                if (HasMappedPower(abilityProtoRef) || GetMappedPowerFromOriginalPower(abilityProtoRef) != PrototypeId.Invalid)
                    return AbilitySlotOpValidateResult.Valid;

                return AbilitySlotOpValidateResult.AvatarIsInCombat;
            }
#endif

            Prototype abilityProto = abilityProtoRef.As<Prototype>();
            PowerPrototype powerProto = abilityProto as PowerPrototype;
            ItemPrototype itemProto = abilityProto as ItemPrototype;

            if (!Verify.IsTrue(powerProto != null || itemProto?.AbilitySettings != null)) return AbilitySlotOpValidateResult.GenericError;

            if (powerProto != null)
            {
                // Mapped powers have their own validation
                if (HasMappedPower(abilityProtoRef))
                    return AbilitySlotOpValidateResult.Valid;

                if (skipEquipValidation == false)
                {
                    AbilitySlotOpValidateResult isPowerEquippableResult = IsPowerEquippable(abilityProtoRef);
                    if (isPowerEquippableResult != AbilitySlotOpValidateResult.Valid)
                        return isPowerEquippableResult;
                }
            }

            if (itemProto != null)
            {
                if (itemProto.AbilitySettings.OnlySlottableWhileEquipped && FindAbilityItem(itemProto) == InvalidId)
                    return AbilitySlotOpValidateResult.ItemNotEquipped;
            }

            return CheckAbilitySlotRestrictions(abilityProtoRef, slot);
        }

        private AbilitySlotOpValidateResult IsPowerEquippable(PrototypeId powerProtoRef)
        {
            AbilitySlotOpValidateResult staticResult = IsPowerEquippable(PrototypeDataRef, powerProtoRef);
            if (staticResult != AbilitySlotOpValidateResult.Valid)
                return staticResult;

            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return AbilitySlotOpValidateResult.GenericError;

            PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(powerProto)) return AbilitySlotOpValidateResult.GenericError;

            if (powerProto.PowerCategory == PowerCategoryType.NormalPower)
            {
                int powerRank = GetPowerRank(powerProtoRef);
                if (powerRank <= 0)
                {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                    return AbilitySlotOpValidateResult.PowerNotUnlocked;
#else
                    return AbilitySlotOpValidateResult.PowerNoPointsAllocated;
#endif
                }
            }

            return AbilitySlotOpValidateResult.Valid;
        }

        private static AbilitySlotOpValidateResult IsPowerEquippable(PrototypeId avatarProtoRef, PrototypeId powerProtoRef)
        {
            PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
            if (!Verify.IsNotNull(powerProto)) return AbilitySlotOpValidateResult.GenericError;

            if (powerProto.UsableByAll)
                return AbilitySlotOpValidateResult.Valid;

            // Check avatar-specific restrictions
            AvatarPrototype avatarProto = avatarProtoRef.As<AvatarPrototype>();
            if (!Verify.IsNotNull(avatarProto)) return AbilitySlotOpValidateResult.GenericError;

            if (avatarProto.HasPowerProgressionTables == false || avatarProto.HasPowerInPowerProgression(powerProtoRef) == false)
                return AbilitySlotOpValidateResult.PowerNotUsableByAvatar;

            return AbilitySlotOpValidateResult.Valid;
        }

        private AbilitySlotOpValidateResult ValidateAbilitySwap(AbilitySlot slotA, AbilitySlot slotB)
        {
            // This is a one way check, in this case slotA is the source and slotB is the destination
            if (slotA == slotB)
                return AbilitySlotOpValidateResult.SwapSameSlot;

            if (!Verify.IsTrue(IsActiveAbilitySlot(slotA) && IsActiveAbilitySlot(slotB))) return AbilitySlotOpValidateResult.PowerSlotMismatch;

            AbilityKeyMapping keyMapping = _currentAbilityKeyMapping;
            if (!Verify.IsNotNull(keyMapping)) return AbilitySlotOpValidateResult.GenericError;

            PrototypeId abilityA = keyMapping.GetAbilityInAbilitySlot(slotA);
            if (abilityA != PrototypeId.Invalid && IsAbilityEquippableInSlot(abilityA, slotB, true) != AbilitySlotOpValidateResult.Valid)
                return AbilitySlotOpValidateResult.PowerSlotMismatch;

            return AbilitySlotOpValidateResult.Valid;
        }

        /// <summary>
        /// Checks if an <see cref="AbilitySlot"/> is valid and not a hotkey.
        /// </summary>
        public static bool IsActiveAbilitySlot(AbilitySlot slot)
        {
            return (slot >= AbilitySlot.ActiveFirst && slot <= AbilitySlot.ActiveLast) || IsDedicatedAbilitySlot(slot);
        }

        /// <summary>
        /// Checks if an <see cref="AbilitySlot"/> is an action key slot (non-mouse bindable slot).
        /// </summary>
        public static bool IsActionKeyAbilitySlot(AbilitySlot slot)
        {
            return slot >= AbilitySlot.ActionKeyFirst && slot <= AbilitySlot.ActionKeyLast;
        }

#if GAME_VERSION_1_48
        /// <summary>
        /// Checks if an <see cref="AbilitySlot"/> is a hotkey slot (F1-F6 bindings).
        /// </summary>
        public static bool IsHotkeyAbilitySlot(AbilitySlot abilitySlot)
        {
            return abilitySlot >= AbilitySlot.HotkeyFirst && abilitySlot <= AbilitySlot.HotkeyLast;
        }
#endif

        /// <summary>
        /// Checks if an <see cref="AbilitySlot"/> is a dedicated ability slot (ultimate, travel, etc.).
        /// </summary>
        public static bool IsDedicatedAbilitySlot(AbilitySlot slot)
        {
            return slot >= AbilitySlot.DedicatedFirst && slot <= AbilitySlot.DedicatedLast;
        }

        public static AbilitySlotOpValidateResult CheckAbilitySlotRestrictions(PrototypeId abilityProtoRef, AbilitySlot slot)
        {
            if (!Verify.IsTrue(IsActiveAbilitySlot(slot))) return AbilitySlotOpValidateResult.GenericError;
            
            Prototype abilityProto = abilityProtoRef.As<Prototype>();
            PowerPrototype powerProto = abilityProto as PowerPrototype;
            ItemPrototype itemProto = abilityProto as ItemPrototype;

            if (!Verify.IsTrue(powerProto != null || itemProto?.AbilitySettings != null)) return AbilitySlotOpValidateResult.GenericError;

            if (powerProto != null)
            {
                if (powerProto.Activation != PowerActivationType.Instant &&
                    powerProto.Activation != PowerActivationType.InstantTargeted &&
                    powerProto.Activation != PowerActivationType.TwoStageTargeted)
                {
                    return AbilitySlotOpValidateResult.PowerNotActive;
                }
            }

            if (CanActionSlotContainPowerOrItem(abilityProtoRef, slot) == false)
                return AbilitySlotOpValidateResult.PowerSlotMismatch;

            return AbilitySlotOpValidateResult.Valid;
        }

        public static bool CanActionSlotContainPowerOrItem(PrototypeId abilityProtoRef, AbilitySlot slot)
        {
            if (!Verify.IsTrue(abilityProtoRef != PrototypeId.Invalid)) return false;
            if (!Verify.IsTrue(IsActiveAbilitySlot(slot))) return false;

            // Dedicated slots (medkit, ultimate, etc.) cannot hold arbitrary abilities
            if (IsDedicatedAbilitySlot(slot))
                return false;

            if (ValidAbilitySlotItemOrPower(abilityProtoRef) == false)
                return false;

            AbilitySlotRestrictionPrototype restrictionProto = GetAbilitySlotRestrictionPrototype(abilityProtoRef);

            if (restrictionProto == null)
                return true;

            if (restrictionProto.LeftMouseSlotOK && slot == AbilitySlot.PrimaryAction)
                return true;

            if (restrictionProto.RightMouseSlotOK && slot == AbilitySlot.SecondaryAction)
                return true;

            if (restrictionProto.ActionKeySlotOK && IsActionKeyAbilitySlot(slot))
                return true;

            return false;
        }

        public static bool ValidAbilitySlotItemOrPower(PrototypeId abilityProtoRef)
        {
            Prototype abilityProto = abilityProtoRef.As<Prototype>();
            PowerPrototype powerProto = abilityProto as PowerPrototype;
            ItemPrototype itemProto = abilityProto as ItemPrototype;

            return powerProto != null || itemProto?.AbilitySettings != null;
        }

        public static AbilitySlotRestrictionPrototype GetAbilitySlotRestrictionPrototype(PrototypeId abilityProtoRef)
        {
            if (abilityProtoRef == PrototypeId.Invalid)
                return null;

            Prototype abilityProto = abilityProtoRef.As<Prototype>();

            if (abilityProto is PowerPrototype powerProto)
                return powerProto.SlotRestriction;

            if (abilityProto is ItemPrototype itemProto)
                return itemProto.AbilitySettings.AbilitySlotRestriction;

            return null;
        }

        #endregion

        #region Resources

        public bool CanGainOrRegenEndurance(ManaType manaType)
        {
            if (Properties[PropertyEnum.ForceEnduranceRegen, manaType])
                return true;

            return Properties[PropertyEnum.DisableEnduranceGain, manaType] == false &&
                   Properties[PropertyEnum.DisableEnduranceRegen, manaType] == false;
        }

        public bool ResetResources(bool avatarSwap)
        {
            // Primary resources
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                ManaType manaType = primaryManaBehaviorProto.ManaType;
                float endurance = primaryManaBehaviorProto.StartsEmpty ? 0f : Properties[PropertyEnum.EnduranceMax, manaType];
                Properties[PropertyEnum.Endurance, manaType] = endurance;
            }

            // Secondary resources
            SecondaryResourceManaBehaviorPrototype secondaryResourceManaBehaviorProto = GetSecondaryResourceManaBehavior();
            if (secondaryResourceManaBehaviorProto == null)
                return true;
            
            if (avatarSwap == false || secondaryResourceManaBehaviorProto.ResetOnAvatarSwap)
            {
                float secondaryResource = secondaryResourceManaBehaviorProto.StartsEmpty ? 0f : Properties[PropertyEnum.SecondaryResourceMax];
                Properties[PropertyEnum.SecondaryResource] = secondaryResource;
            }

            return true;
        }

        private bool InitializePrimaryManaBehaviors()
        {
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                ManaType manaType = primaryManaBehaviorProto.ManaType;

                // Set base value
                Curve manaCurve = GameDatabase.GetCurve(primaryManaBehaviorProto.BaseEndurancePerLevel);
                if (!Verify.IsNotNull(manaCurve))
                    continue;

                Properties[PropertyEnum.EnduranceBase, manaType] = manaCurve.GetAt(CharacterLevel);

                // Restore to full if needed
                if (primaryManaBehaviorProto.StartsEmpty == false)
                    Properties[PropertyEnum.Endurance, manaType] = Properties[PropertyEnum.EnduranceMax, manaType];

                // Start regen
                Properties[PropertyEnum.DisableEnduranceRegen, manaType] = primaryManaBehaviorProto.StartsWithRegenEnabled == false;

                // Do common mana init
                AssignManaBehaviorPowers(primaryManaBehaviorProto);
            }

            return true;
        }

        private bool InitializeSecondaryManaBehaviors()
        {
            // Secondary resource base is already present in the prototype's property collection as a curve property
            SecondaryResourceManaBehaviorPrototype secondaryManaBehaviorProto = GetSecondaryResourceManaBehavior();
            if (secondaryManaBehaviorProto == null)
                return false;

            AssignManaBehaviorPowers(secondaryManaBehaviorProto);
            return true;
        }

        private bool AssignManaBehaviorPowers(ManaBehaviorPrototype manaBehaviorProto)
        {
            if (manaBehaviorProto.Powers.IsNullOrEmpty())
                return true;

            PowerIndexProperties indexProps = new(0, CharacterLevel, CombatLevel);

            foreach (PrototypeId powerProtoRef in manaBehaviorProto.Powers)
            {
                if (GetPower(powerProtoRef) == null)
                {
                    Power power = AssignPower(powerProtoRef, indexProps);
                    Verify.IsNotNull(power, $"Failed to assign mana behavior power {powerProtoRef.GetName()} to [{this}]");
                }
            }

            return true;
        }

        private void UnassignManaBehaviorPowers(ManaBehaviorPrototype manaBehaviorProto)
        {
            if (manaBehaviorProto.Powers.IsNullOrEmpty())
                return;

            foreach (PrototypeId powerProtoRef in manaBehaviorProto.Powers)
            {
                if (GetPower(powerProtoRef) != null)
                {
                    bool unassigned = UnassignPower(powerProtoRef);
                    Verify.IsTrue(unassigned, $"Failed to unassign mana behavior power {powerProtoRef.GetName()} from [{this}]");
                }
            }
        }

        public PrimaryResourceManaBehaviorPrototype[] GetPrimaryResourceManaBehaviors()
        {
            PrimaryResourceManaBehaviorPrototype[] behaviors = AvatarPrototype?.PrimaryResourceBehaviors;
            if (!Verify.IsTrue(behaviors.HasValue())) return Array.Empty<PrimaryResourceManaBehaviorPrototype>();
            return behaviors;
        }

        private PrimaryResourceManaBehaviorPrototype GetPrimaryResourceManaBehavior(ManaType manaType)
        {
            PrimaryResourceManaBehaviorPrototype[] behaviors = AvatarPrototype?.PrimaryResourceBehaviors;
            if (!Verify.IsTrue(behaviors.HasValue())) return null;

            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in behaviors)
            {
                if (primaryManaBehaviorProto.ManaType == manaType)
                    return primaryManaBehaviorProto;
            }

            return null;
        }

        private SecondaryResourceManaBehaviorPrototype GetSecondaryResourceManaBehavior()
        {
            PrototypeId secondaryResourceOverrideProtoRef = Properties[PropertyEnum.SecondaryResourceOverride];
            if (secondaryResourceOverrideProtoRef != PrototypeId.Invalid)
                return secondaryResourceOverrideProtoRef.As<SecondaryResourceManaBehaviorPrototype>();

            return AvatarPrototype?.SecondaryResourceBehavior;
        }

        private float GetEnduranceMax(ManaType manaType)
        {
            float enduranceMax = Properties[PropertyEnum.EnduranceBase, manaType];
            enduranceMax *= 1f + Properties[PropertyEnum.EndurancePctBonus, manaType];
            enduranceMax += Properties[PropertyEnum.EnduranceAddBonus, manaType];
            enduranceMax += Properties[PropertyEnum.EnduranceAddBonus, ManaType.TypeAll];
            return enduranceMax;
        }

        private bool EnableEnduranceRegen(ManaType manaType)
        {
            // NOTE: Validation in GetPrimaryResourceManaBehavior() will ensure that we won't get an invalid mana type index here
            PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto = GetPrimaryResourceManaBehavior(manaType);
            if (!Verify.IsNotNull(primaryManaBehaviorProto)) return false;

            // Remove the flag that prevents endurance regen
            Properties.RemoveProperty(new(PropertyEnum.DisableEnduranceRegen, manaType));

            // Initialize or reset the update event pointer for this mana type
            int index = (int)manaType;

            if (_updateEnduranceEvents[index] == null)
                _updateEnduranceEvents[index] = new();
            else
                Game.GameEventScheduler?.CancelEvent(_updateEnduranceEvents[index]);

            // Schedule the next update
            TimeSpan regenUpdateTime = TimeSpan.FromMilliseconds(primaryManaBehaviorProto.RegenUpdateTimeMS);
            ScheduleEntityEvent(_updateEnduranceEvents[index], regenUpdateTime, manaType);

            return true;
        }

        private void CancelEnduranceEvents()
        {
            EventScheduler scheduler = Game.GameEventScheduler;
            
            foreach (var enableEvent in _enableEnduranceRegenEvents)
            {
                if (enableEvent != null)
                    scheduler.CancelEvent(enableEvent);
            }

            foreach (var updateEvent in _updateEnduranceEvents)
            {
                if (updateEvent != null)
                    scheduler.CancelEvent(updateEvent);
            }
        }

        private bool UpdateEndurance(ManaType manaType)
        {
            // NOTE: Validation in GetPrimaryResourceManaBehavior() will ensure that we won't get an invalid mana type index here
            PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto = GetPrimaryResourceManaBehavior(manaType);
            if (!Verify.IsNotNull(primaryManaBehaviorProto)) return false;

            // Run the regen eval if regen is enabled
            EvalPrototype evalProto = primaryManaBehaviorProto.EvalOnEnduranceUpdate;
            if (CanGainOrRegenEndurance(manaType) && evalProto != null)
            {
                using var evalContextHandle = EvalContextDataPool.Get(out EvalContextData evalContext);
                evalContext.SetVar_PropertyCollectionPtr(EvalContext.Default, Properties);
                evalContext.SetVar_PropertyCollectionPtr(EvalContext.Entity, Properties);

                bool evalSucceeded = Eval.RunBool(evalProto, evalContext);
                Verify.IsTrue(evalSucceeded, $"The following EvalOnEnduranceUpdate in an avatar failed:\nEval: [{evalProto.ExpressionString()}]\nAvatar: [{this}]");
            }

            // Initialize or reset the update event pointer for this mana type
            int index = (int)manaType;

            if (_updateEnduranceEvents[index] == null)
                _updateEnduranceEvents[index] = new();
            else
                Game.GameEventScheduler?.CancelEvent(_updateEnduranceEvents[index]);

            // Schedule the next update
            TimeSpan regenUpdateTime = TimeSpan.FromMilliseconds(primaryManaBehaviorProto.RegenUpdateTimeMS);
            ScheduleEntityEvent(_updateEnduranceEvents[index], regenUpdateTime, manaType);

            return true;
        }

        #endregion

        #region Conditions

        /// <summary>
        /// Pauses or unpauses boost <see cref="Condition"/> instances applied to this <see cref="Avatar"/>.
        /// </summary>
        public void UpdateBoostConditionPauseState(bool pause)
        {
            if (pause)
            {
                foreach (Condition condition in ConditionCollection)
                {
                    if (condition.IsBoost() == false)
                        continue;

                    if (condition.IsPaused)
                        continue;

                    ConditionCollection.PauseCondition(condition, true);
                }
            }
            else
            {
                foreach (Condition condition in ConditionCollection)
                {
                    if (condition.IsBoost() == false)
                        continue;

                    if (condition.IsPaused == false)
                        continue;

                    ConditionCollection.UnpauseCondition(condition, true);
                }
            }
        }

        #endregion

        #region Leveling

        public override void InitializeLevel(int newLevel)
        {
            base.InitializeLevel(newLevel);
            CombatLevel = newLevel;
        }

        public override long AwardXP(long amount, long minAmount, bool showXPAwardedText)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return 0;

            // No more XP for capped starters
            if (player.HasAvatarAsCappedStarter(this))
                return 0;

            // The base method applies the cosmic prestige xp penalty, we use the original amount to calculate AA/legendary/team-up xp
            long awardedAmount = base.AwardXP(amount, minAmount, showXPAwardedText);

            // Award alternate advancement XP (omega or infinity)
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (Game.InfinitySystemEnabled)
            {
                float infinityLiveTuningMult = 1f;
                if (LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_RespectLevelForInfinityXP) == 0f || player.CanUseLiveTuneBonuses())
                    infinityLiveTuningMult = Math.Max(LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_InfinityXPPct), 0f);

                player.AwardInfinityXP((long)(amount * infinityLiveTuningMult), true);
            }
            else
#endif
            {
#if !GAME_VERSION_1_53
                float omegaLiveTuningMult = 1f;
                if (LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_RespectLevelForOmegaXP) == 0f || player.CanUseLiveTuneBonuses())
                    omegaLiveTuningMult = Math.Max(LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_OmegaXPPct), 0f);

                player.AwardOmegaXP((long)(amount * omegaLiveTuningMult), true);
#endif
            }

            // Award XP to the equipped legendary item if there is one
            Inventory legendaryInventory = GetInventory(InventoryConvenienceLabel.AvatarLegendary);
            if (legendaryInventory != null)
            {
                ulong legendaryItemId = legendaryInventory.GetEntityInSlot(0);
                if (legendaryItemId != InvalidId)
                {
                    Item legendaryItem = Game.EntityManager.GetEntity<Item>(legendaryItemId);
                    if (Verify.IsNotNull(legendaryItem))
                        legendaryItem.AwardAffixXP(amount);
                }
            }

            // Award XP to the current team-up as well if there is one
            CurrentTeamUpAgent?.AwardXP(amount, 0, showXPAwardedText);

            return awardedAmount;
        }

        public static int GetAvatarLevelCap()
        {
            AdvancementGlobalsPrototype advancementProto = GameDatabase.AdvancementGlobalsPrototype;
            return advancementProto != null ? advancementProto.GetAvatarLevelCap() : 0;
        }

        public static int GetStarterAvatarLevelCap()
        {
            AdvancementGlobalsPrototype advancementProto = GameDatabase.AdvancementGlobalsPrototype;
            return advancementProto != null ? advancementProto.StarterAvatarLevelCap : 0;
        }

        public override long GetLevelUpXPRequirement(int level)
        {
            AdvancementGlobalsPrototype advancementProto = GameDatabase.AdvancementGlobalsPrototype;
            if (!Verify.IsNotNull(advancementProto)) return 0;

            return advancementProto.GetAvatarLevelUpXPRequirement(level);
        }

        public override float GetPrestigeXPFactor()
        {
            int prestigeLevel = PrestigeLevel;
            if (prestigeLevel == 0)
                return 1f;

            AdvancementGlobalsPrototype advancementProto = GameDatabase.AdvancementGlobalsPrototype;

#if GAME_VERSION_1_53 && PLATFORM_TYPE_PC
            Curve pctXPFromPrestigeLevelCurve = advancementProto.LevelingDataPC.PctXPFromPrestigeLevelCurve.AsCurve();
#else
            Curve pctXPFromPrestigeLevelCurve = advancementProto.PctXPFromPrestigeLevelCurve.AsCurve();
#endif
            if (!Verify.IsNotNull(pctXPFromPrestigeLevelCurve)) return 1f;

            if (prestigeLevel == advancementProto.MaxPrestigeLevel)
            {
                float liveTuningXPPct = LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_CosmicPrestigeXPPct);
                if (liveTuningXPPct != 1f)
                    return liveTuningXPPct;
            }

            return pctXPFromPrestigeLevelCurve.GetAt(prestigeLevel);
        }

        public override int TryLevelUp(Player owner, bool isInitializing = false)
        {
            int levelDelta = base.TryLevelUp(owner, isInitializing);

            if (isInitializing)
            {
                CombatLevel = CharacterLevel;
                owner.OnAvatarCharacterLevelChanged(this);
            }
            else if (levelDelta != 0)
            {
                CombatLevel = Math.Clamp(CombatLevel + levelDelta, 1, GetAvatarLevelCap());

                owner.ScheduleCommunityBroadcast();
            }

            return levelDelta;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public long ApplyXPModifiers(long xp, bool applyKillBonus, TuningTable difficultyTable = null)
#else
        public long ApplyXPModifiers(long xp, bool applyKillBonus, DifficultyTable difficultyTable = null)
#endif
        {
            if (IsInWorld == false)
                return 0;

            // Flat per kill bonus (optionally capped by a percentage)
            if (applyKillBonus)
            {
                long killBonus = Properties[PropertyEnum.ExperienceBonusPerKill];

                long killBonusMax = (long)(xp * (float)Properties[PropertyEnum.ExperienceBonusPerKillMaxPct]);
                if (killBonusMax > 0)
                    killBonus = Math.Min(killBonus, killBonusMax);

                xp += killBonus;
            }

            // Calculate the multiplier
            float xpMult = GetAvatarXPMultiplier();

            // Region bonus
            Region region = Region;
            if (region != null)
                xpMult *= 1f + region.Properties[PropertyEnum.ExperienceBonusPct];

            // Tuning table modifiers
            if (difficultyTable != null)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                TuningPrototype difficultyProto = difficultyTable.Prototype;
#else
                DifficultyPrototype difficultyProto = difficultyTable.Prototype;
#endif
                if (!Verify.IsNotNull(difficultyProto)) return 0;

                // Apply difficulty index modifier
                Curve difficultyIndexCurve = difficultyProto.PlayerXPByDifficultyIndexCurve.AsCurve();
                if (!Verify.IsNotNull(difficultyIndexCurve)) return 0;
                xpMult *= difficultyIndexCurve.GetAt(difficultyTable.DifficultyIndex);

                // Apply unconditional tuning table multiplier
                xpMult *= difficultyProto.PctXPMultiplier;

                // Party
                xpMult *= GetPartyXPMultiplier(difficultyProto);
            }

            // Live tuning
            xpMult *= GetLiveTuningXPMultiplier();

            return (long)(xp * xpMult);
        }

        protected override bool OnLevelUp(int oldLevel, int newLevel, bool restoreHealthAndEndurance = true)
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            // Check stat changes (this code also runs to initialize stats in ApplyInitialReplicationState())
            bool statsChanged = false;
            if (avatarProto.StatProgressionTable.HasValue())
            {
                foreach (PrototypeId statProgressionEntryProtoRef in avatarProto.StatProgressionTable)
                {
                    StatProgressionEntryPrototype statProgressionEntryProto = statProgressionEntryProtoRef.As<StatProgressionEntryPrototype>();
                    if (!Verify.IsNotNull(statProgressionEntryProto))
                        continue;

                    if (newLevel < statProgressionEntryProto.Level)
                        continue;

                    statsChanged |= statProgressionEntryProto.TryUpdateStats(Properties);
                }
            }

            // Stat refreshes are scheduled on stat changes, but even if our stats didn't change,
            // we still need to refresh here, because some stats use avatar level in their formulas.
            if (statsChanged == false)
                ScheduleStatsPowerRefresh();

            if (IsInWorld)
                UpdateAvatarSynergyCondition();

            // Notify clients
            SendLevelUpMessage();

            // Unlock new powers
            if (IsInWorld)
            {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                UpdateTalentPowers();
#else
                UpdateSpecializationPowers();
#endif
                UpdatePowerProgressionPowers(false);
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                UpdateTravelPower();
#endif
            }

#if GAME_VERSION_1_48
            UpdatePowerPointsUnspent();
#endif

            // Remove items that are no longer equippable (e.g. if we are leveling down via prestige)
            CheckEquipmentRestrictions();

            // Restore health if needed
            if (restoreHealthAndEndurance && IsDead == false)
                Properties[PropertyEnum.Health] = Properties[PropertyEnum.HealthMax];

            // Update endurance
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
            {
                ManaType manaType = primaryManaBehaviorProto.ManaType;

                // Update the base value
                Curve manaCurve = GameDatabase.GetCurve(primaryManaBehaviorProto.BaseEndurancePerLevel);
                if (!Verify.IsNotNull(manaCurve))
                    continue;

                Properties[PropertyEnum.EnduranceBase, manaType] = manaCurve.GetAt(newLevel);

                // Restore to max if needed
                if (restoreHealthAndEndurance && primaryManaBehaviorProto.RestoreToMaxOnLevelUp && IsDead == false)
                    Properties[PropertyEnum.Endurance, manaType] = Properties[PropertyEnum.EnduranceMax, manaType];
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (IsInWorld)
                AutoSlotPowers();
#endif

            var player = GetOwnerOfType<Player>();
            if (player == null) return false;

            player.ScheduleCommunityBroadcast();
            Region?.AvatarLeveledUpEvent.Invoke(new(player, PrototypeDataRef, newLevel));

            return true;
        }

        protected override void SetCharacterLevel(int characterLevel)
        {
            int oldLevel = CharacterLevel;

            base.SetCharacterLevel(characterLevel);

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (characterLevel != oldLevel)
                UpdateAvatarSynergyUnlocks(oldLevel, characterLevel);
#endif

            Player player = GetOwnerOfType<Player>();
            if (player == null) return;

            player.OnAvatarCharacterLevelChanged(this);
            player.OnScoringEvent(new(ScoringEventType.AvatarLevel, characterLevel));

            if (IsAtLevelCap)
            {
                int count = ScoringEvents.GetPlayerAvatarsAtLevelCap(player);
                player.OnScoringEvent(new(ScoringEventType.AvatarsAtLevelCap, count));

                if (IsAtMaxPrestigeLevel())
                {
                    count = ScoringEvents.GetPlayerAvatarsAtPrestigeLevelCap(player);
                    player.OnScoringEvent(new(ScoringEventType.AvatarsAtPrestigeLevelCap, count));
                }
            }
        }

        protected override void SetCombatLevel(int combatLevel)
        {
            base.SetCombatLevel(combatLevel);

            Agent teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent != null)
                teamUpAgent.CombatLevel = combatLevel;

            Agent cotrolledAgent = ControlledAgent;
            if (cotrolledAgent != null)
                cotrolledAgent.CombatLevel = combatLevel;
        }

        #endregion

        #region Interaction

        public override bool UseInteractableObject(ulong entityId, PrototypeId missionRef)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            Region region = Region;
            if (region == null)
            {
                // We need to send NetMessageMissionInteractRelease here, or the client UI will get locked
                player.MissionInteractRelease(this, missionRef);
                return false;
            }

            if (entityId == InvalidId)
            {
                region?.NotificationInteractEvent.Invoke(new(player, missionRef));
                return true;
            }

            WorldEntity interactableObject = Game.EntityManager.GetEntity<WorldEntity>(entityId);
            if (interactableObject == null || CanInteract(player, interactableObject) == false)
            {
                player.MissionInteractRelease(this, missionRef);
                return false;
            }

            WorldEntityPrototype objectProto = interactableObject.WorldEntityPrototype;
            if (objectProto.PreInteractPower != null)
            {
                ulong targetId = player.Properties[PropertyEnum.InteractReadyForTargetId];
                player.Properties.RemoveProperty(PropertyEnum.InteractReadyForTargetId);
                if (!Verify.IsTrue(targetId == entityId)) return false;
            }

            if (interactableObject.IsInWorld == false && interactableObject is Item item)
                item.InteractWithAvatar(this);

            region.PlayerInteractEvent.Invoke(new(player, interactableObject, missionRef));

            if (interactableObject.Properties[PropertyEnum.EntSelActHasInteractOption])
                interactableObject.TriggerEntityActionEvent(EntitySelectorActionEventType.OnPlayerInteract);

            player.OnScoringEvent(new(ScoringEventType.EntityInteract, interactableObject.Prototype));

            if (interactableObject is Transition transition)
                transition.UseTransition(player);

            interactableObject.OnInteractedWith(this);

            return true;
        }

        private bool CanInteract(Player player, WorldEntity interactableObject)
        {
            if (IsAliveInWorld == false) return false;

            if (interactableObject.IsInWorld)
            {
                if (InInteractRange(interactableObject, InteractionMethod.Use) == false) return false;
            }
            else
            {
                if (player.Owns(interactableObject.Id) == false) return false;
            }

            InteractData data = null;
            var iteractionStatus = InteractionManager.CallGetInteractionStatus(new EntityDesc(interactableObject), this, 
                InteractionOptimizationFlags.None, InteractionFlags.None, ref data);
            return iteractionStatus != InteractionMethod.None;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public override int GetInteractRange()
        {
            if (IsUsingGamepadInput)
            {
                GamepadGlobalsPrototype gamepadGlobals = GameDatabase.GamepadGlobalsPrototype;
                if (!Verify.IsNotNull(gamepadGlobals)) return 0;

                return gamepadGlobals.GamepadInteractRange;
            }

            return base.GetInteractRange();
        }
#else
        public override int GetInteractFallbackRange()
        {
            if (IsUsingGamepadInput)
            {
                ControllerGlobalsPrototype controllerGlobals = GameDatabase.ControllerGlobalsPrototype;
                if (!Verify.IsNotNull(controllerGlobals)) return 0;

                return controllerGlobals.ControllerInteractFallbackRange;
            }

            return base.GetInteractFallbackRange();
        }
#endif

        public override bool InInteractRange(WorldEntity interactee, InteractionMethod interaction, bool interactFallbackRange = false)
        {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (IsUsingGamepadInput)
            {
                if (!Verify.IsTrue(IsSingleInteraction(interaction) || interaction.HasFlag(InteractionMethod.Throw) == false)) return false;

                if (IsInWorld == false || interactee.IsInWorld == false)
                    return false;

                return InGamepadInteractRange(interactee);
            }

            return base.InInteractRange(interactee, interaction, interactFallbackRange);
#else
            if (!Verify.IsNotNull(interactee)) return false;

            return base.InInteractRange(interactee, interaction, interactFallbackRange || IsUsingGamepadInput);
#endif
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public bool InGamepadInteractRange(WorldEntity interactee)
        {
            GamepadGlobalsPrototype gamepadGlobals = GameDatabase.GamepadGlobalsPrototype;
            if (!Verify.IsNotNull(gamepadGlobals)) return false;

            if (RegionLocation.Region == null)
                return false;

            Vector3 direction = Forward;
            Vector3 interacteePosition = interactee.RegionLocation.Position;
            Vector3 avatarPosition = RegionLocation.Position;
            Vector3 velocity = Vector3.Normalize2D(interacteePosition - avatarPosition);

            float minAngle = Math.Abs(MathHelper.ToDegrees(Vector3.Angle2D(direction, velocity)));
            float distance = Vector3.Distance2D(interacteePosition, avatarPosition);

            if (distance < Bounds.Radius + gamepadGlobals.GamepadInteractBoundsIncrease)
                return true;

            if (minAngle < gamepadGlobals.GamepadInteractionHalfAngle)
            {
                Bounds capsuleBound = new();
                capsuleBound.InitializeCapsule(0.0f, 500, BoundsCollisionType.Overlapping, BoundsFlags.None);
                capsuleBound.Center = avatarPosition + (direction * gamepadGlobals.GamepadInteractionOffset);

                velocity *= gamepadGlobals.GamepadInteractRange + Bounds.Radius;
                float timeOfIntersection = 1.0f;
                Vector3? resultNormal = null;
                return capsuleBound.Sweep(ref interactee.Bounds, Vector3.Zero, velocity, ref timeOfIntersection, ref resultNormal);
            }

            return false;
        }
#endif

        #endregion

        #region Inventories

        public InventoryResult GetEquipmentInventoryAvailableStatus(PrototypeId invProtoRef)
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return InventoryResult.UnknownFailure;

            foreach (AvatarEquipInventoryAssignmentPrototype equipInvEntryProto in avatarProto.EquipmentInventories)
            {
                if (!Verify.IsNotNull(equipInvEntryProto))
                    continue;

                if (equipInvEntryProto.Inventory.DataRef == invProtoRef)
                {
                    if (CharacterLevel < equipInvEntryProto.UnlocksAtCharacterLevel)
                        return InventoryResult.InvalidEquipmentInventoryNotUnlocked;
                    else
                        return InventoryResult.Success;
                }
            }

            return InventoryResult.UnknownFailure;
        }

        /// <summary>
        /// Validates item movement when equipping items to an avatar.
        /// </summary>
        /// <remarks>
        /// In practice this validates only artifacts equipment.
        /// </remarks>
        public static InventoryResult ValidateEquipmentChange(Game game, Item itemToBeMoved, ref InventoryLocation fromInvLoc, ref InventoryLocation toInvLoc, out Item resultItem)
        {
            resultItem = null;

            if (!Verify.IsTrue(itemToBeMoved.InventoryLocation == fromInvLoc)) return InventoryResult.Invalid;
            
            // Validate only items that are being moved to avatar inventories (i.e. being equipped)
            Avatar containerAvatar = game.EntityManager.GetEntity<Avatar>(toInvLoc.ContainerId);
            if (containerAvatar == null)
                return InventoryResult.Success;

            // Validate only artifacts (TODO: make sure this is the case in other versions of the game)
            if (toInvLoc.IsArtifactInventory == false || fromInvLoc.IsArtifactInventory)
                return InventoryResult.Success;

            using var otherArtifactInvsHandle = ListPool<Inventory>.Get(out List<Inventory> otherArtifactInvs);

            switch (toInvLoc.InventoryConvenienceLabel)
            {
                case InventoryConvenienceLabel.AvatarArtifact1:
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact2));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact3));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact4));
                    break;

                case InventoryConvenienceLabel.AvatarArtifact2:
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact1));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact3));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact4));
                    break;

                case InventoryConvenienceLabel.AvatarArtifact3:
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact1));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact2));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact4));
                    break;

                case InventoryConvenienceLabel.AvatarArtifact4:
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact1));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact2));
                    otherArtifactInvs.Add(containerAvatar.GetInventory(InventoryConvenienceLabel.AvatarArtifact3));
                    break;
            }

            if (!Verify.IsTrue(otherArtifactInvs[0] != null && otherArtifactInvs[1] != null && otherArtifactInvs[2] != null)) return InventoryResult.Invalid;

            EntityManager entityManager = game.EntityManager;
            for (int i = 0; i < otherArtifactInvs.Count; i++)
            {
                if (otherArtifactInvs[i].Count == 0)
                    continue;

                ulong otherArtifactId = otherArtifactInvs[i].GetEntityInSlot(0);
                Item otherArtifact = entityManager.GetEntity<Item>(otherArtifactId);
                if (!Verify.IsNotNull(otherArtifact)) return InventoryResult.Invalid;

                if (itemToBeMoved.PrototypeDataRef == otherArtifact.PrototypeDataRef)
                    return InventoryResult.InvalidTwoOfSameArtifact;

                if (itemToBeMoved.CanBeEquippedWithItem(otherArtifact) == false)
                {
                    resultItem = otherArtifact;
                    return InventoryResult.InvalidRestrictedByOtherItem;
                }
            }

            return InventoryResult.Success;
        }

        public override void OnOtherEntityAddedToMyInventory(Entity entity, ref InventoryLocation invLoc, bool unpackedArchivedEntity)
        {
            base.OnOtherEntityAddedToMyInventory(entity, ref invLoc, unpackedArchivedEntity);

            if (entity is not Item item)
                return;

            InventoryCategory category = invLoc.InventoryCategory;
            InventoryConvenienceLabel convenienceLabel = invLoc.InventoryConvenienceLabel;

            // Costume can be changed for library avatars
            if (convenienceLabel == InventoryConvenienceLabel.Costume)
                ChangeCostume(entity.PrototypeDataRef);

            if (IsInWorld == false)
                return;

            // Do things that require the avatar to be in play

            if (invLoc.InventoryPrototype?.IsEquipmentInventory != true)
                return;

            // Assign powers granted by equipped items
            if (item.GetPowerGranted(out PrototypeId powerProtoRef) && GetPower(powerProtoRef) == null)
            {
                int characterLevel = CharacterLevel;
                int combatLevel = CombatLevel;
                int itemLevel = item.Properties[PropertyEnum.ItemLevel];
                float itemVariation = item.Properties[PropertyEnum.ItemVariation];
                PowerIndexProperties indexProps = new(0, characterLevel, combatLevel, itemLevel, itemVariation);

                Power itemPower = AssignPower(powerProtoRef, indexProps);
                Verify.IsNotNull(itemPower, $"Failed to assign item power {powerProtoRef.GetName()} to avatar {this}");            
            }
            
            OnChangeInventory(item);
        }

        public override void OnOtherEntityRemovedFromMyInventory(Entity entity, ref InventoryLocation invLoc)
        {
            base.OnOtherEntityRemovedFromMyInventory(entity, ref invLoc);

            if (entity is not Item item)
                return;

            InventoryCategory category = invLoc.InventoryCategory;
            InventoryConvenienceLabel convenienceLabel = invLoc.InventoryConvenienceLabel;

            // Costume can be changed for library avatars
            if (convenienceLabel == InventoryConvenienceLabel.Costume)
                ChangeCostume(PrototypeId.Invalid);

            if (IsInWorld == false)
                return;

            // Do things that require the avatar to be in play

            if (invLoc.InventoryPrototype?.IsEquipmentInventory != true)
                return;

            // Unassign powers granted by equipped items
            if (item.GetPowerGranted(out PrototypeId powerProtoRef) && GetPower(powerProtoRef) != null)
                UnassignPower(powerProtoRef);

            OnChangeInventory(item);
        }

        private void OnChangeInventory(Item item)
        {
            var player = GetOwnerOfType<Player>();
            if (player == null) return;
            player.UpdateScoringEventContext();

            if (item.IsGear(AvatarPrototype))
            {
                int count = ScoringEvents.GetAvatarMinGearLevel(this);
                player.OnScoringEvent(new(ScoringEventType.MinGearLevel, Prototype, count));
            }
        }

        protected override bool InitInventories(bool populate)
        {
            bool success = base.InitInventories(populate);

            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            if (Verify.IsTrue(avatarProto.EquipmentInventories.HasValue()))
            {
                foreach (AvatarEquipInventoryAssignmentPrototype equipInvAssignment in avatarProto.EquipmentInventories)
                    success &= Verify.IsTrue(AddInventory(equipInvAssignment.Inventory.DataRef, populate ? equipInvAssignment.LootTable?.DataRef : PrototypeId.Invalid));
            }

            return success;
        }

        #endregion

        #region Equipment Sets

#if GAME_VERSION_1_53
        private void UpdateEquipmentSet(PrototypeId equipmentSetRef)
        {
            EquipmentSetPrototype equipmentSetProto = equipmentSetRef.As<EquipmentSetPrototype>();
            if (!Verify.IsNotNull(equipmentSetProto)) return;

            int setLevel = GetEquipmentSetLevel(equipmentSetRef);
            int setEntryIndex = equipmentSetProto.GetSetEntryIndexFromSetLevel(setLevel);

            // lazy init heap allocated collections to avoid unnecessary GC pressure
            _equipmentSets ??= new();
            ref EquipmentSet set = ref _equipmentSets.GetValueRefOrAddDefault(equipmentSetRef, out bool added);
            if (added)
            {
                set.MaxEntryIndex = -1;
                set.PerEntryProperties = new();
            }

            if (set.MaxEntryIndex == setEntryIndex)
                return;

            if (setEntryIndex > set.MaxEntryIndex)
            {
                // Equip
                for (int curIndex = set.MaxEntryIndex + 1; curIndex <= setEntryIndex; curIndex++)
                {
                    PropertyCollection setEntryProps = null;
                    if (set.PerEntryProperties.Count > curIndex)
                    {
                        setEntryProps = set.PerEntryProperties[curIndex];
                        if (!Verify.IsNotNull(setEntryProps))
                            continue;
                    }
                    else
                    {
                        setEntryProps = new();
                        set.PerEntryProperties.Add(setEntryProps);

                        EquipmentSetEntryPrototype setEntry = equipmentSetProto.GetSetEntry(curIndex);
                        if (!Verify.IsTrue(setEntry != null && setEntry.Properties.HasValue(), $"Unable to get EquipmentSetEntry for Equipment Set Level! entryIndex: {curIndex} Set: {equipmentSetRef.GetName()} Avatar: {this}"))
                            continue;

                        foreach (var setPropertyEntryProto in setEntry.Properties)
                        {
                            if (!Verify.IsNotNull(setPropertyEntryProto))
                                continue;

                            setEntryProps[setPropertyEntryProto.Prop] = setPropertyEntryProto.GetValue(null);
                        }
                    }

                    Properties.AddChildCollection(setEntryProps);
                    UpdateProcEffectPowers(setEntryProps, true);
                }
            }
            else if (setEntryIndex < set.MaxEntryIndex)
            {
                // Unequip
                for (int curIndex = set.MaxEntryIndex; curIndex > setEntryIndex; curIndex--)
                {
                    if (!Verify.IsTrue(set.PerEntryProperties.Count > curIndex))
                        continue;

                    PropertyCollection setEntryProps = set.PerEntryProperties[curIndex];
                    if (!Verify.IsNotNull(setEntryProps))
                        continue;

                    setEntryProps.RemoveFromParent(Properties);
                    UpdateProcEffectPowers(setEntryProps, false);
                }
            }

            set.MaxEntryIndex = setEntryIndex;
        }
#endif

        #endregion

        #region Costumes

        public override AssetId GetEntityWorldAsset()
        {
            AssetId result = AssetId.Invalid;

            TransformModePrototype transformModeProto = CurrentTransformMode.As<TransformModePrototype>();
            if (transformModeProto != null)
            {
                if (transformModeProto.UnrealClassOverrides.HasValue())
                {
                    AssetId currentCostumeAssetRef = GetCurrentCostumeAssetRef();

                    foreach (TransformModeUnrealOverridePrototype overrideProto in transformModeProto.UnrealClassOverrides)
                    {
                        if (!Verify.IsTrue(overrideProto.IncomingUnrealClass != AssetId.Invalid))
                            continue;

                        if (overrideProto.IncomingUnrealClass == currentCostumeAssetRef)
                        {
                            result = overrideProto.TransformedUnrealClass;
                            break;
                        }
                    }
                }

                if (result == AssetId.Invalid)
                    result = transformModeProto.UnrealClass;
            }
            else
            {
                result = GetCurrentCostumeAssetRef();
            }

            Verify.IsTrue(result != AssetId.Invalid, $"Unable to get a valid unreal class asset for avatar [{this}]");
            return result;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public CostumePrototype GetEquippedCostume()
        {
            return EquippedCostumeRef.As<CostumePrototype>();
        }
#else
        public Item GetEquippedCostume()
        {
            Game game = Game;
            if (!Verify.IsNotNull(game)) return null;

            Inventory equippedCostumes = GetInventory(InventoryConvenienceLabel.Costume);
            if (!Verify.IsNotNull(equippedCostumes)) return null;

            // NOTE: The client uses Inventory::Iterator here
            ulong equippedCostumeId = equippedCostumes.GetAnyEntity();
            if (equippedCostumeId == InvalidId)
                return null;

            Item equippedCostume = game.EntityManager.GetEntity<Item>(equippedCostumeId);
            if (!Verify.IsNotNull(equippedCostume)) return null;

            return equippedCostume;
        }
#endif

        public PrototypeId GetCurrentCostumePrototypeRef()
        {
            PrototypeId equippedCostumeRef = EquippedCostumeRef;
            if (equippedCostumeRef != PrototypeId.Invalid)
                return equippedCostumeRef;

            return AvatarPrototype.GetStartingCostumeForPlatform(Game.PlatformType);
        }

        public AssetId GetCurrentCostumeAssetRef()
        {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            // HACK: Return starting costume for Entity/Items/Costumes/Costume.defaults to avoid spam when forcing pre-VU costumes
            CostumePrototype equippedCostume = GetEquippedCostume();
            if (equippedCostume != null && equippedCostume.DataRef != (PrototypeId)10774581141289766864)
                return equippedCostume.CostumeUnrealClass;
#else
            Item equippedCostume = GetEquippedCostume();
            if (equippedCostume != null)
            {
                CostumePrototype costumeProto = equippedCostume.Prototype as CostumePrototype;
                if (Verify.IsNotNull(costumeProto))
                    return costumeProto.CostumeUnrealClass;
            }
#endif

            return GetStartingCostumeAssetRef();
        }

        public AssetId GetStartingCostumeAssetRef()
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return AssetId.Invalid;
            return avatarProto.GetStartingCostumeAssetRef(Game.PlatformType);
        }

        public bool ChangeCostume(PrototypeId costumeProtoRef, bool validate = false)
        {
            Player owner = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(owner)) return false;

            if (costumeProtoRef != PrototypeId.Invalid)
            {
                CostumePrototype costumeProto = GameDatabase.GetPrototype<CostumePrototype>(costumeProtoRef);
                if (!Verify.IsNotNull(costumeProto)) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                if (validate)
                {
                    if (!Verify.IsTrue(owner.HasCostumeUnlocked(costumeProtoRef))) return false;
                    if (!Verify.IsTrue(costumeProto.UsableBy == PrototypeDataRef)) return false;
                }
#endif
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            Properties[PropertyEnum.CostumeCurrent] = costumeProtoRef;
#endif

            // Update avatar library
            // NOTE: Avatar mode is hardcoded to 0 since hardcore and ladder avatars never got implemented
            owner.Properties[PropertyEnum.AvatarLibraryCostume, 0, PrototypeDataRef] = costumeProtoRef;

#if GAME_VERSION_1_53
            if (IsInWorld)
                UpdatePowerProgressionPowers(false);
#endif

            return true;
        }

        public bool GiveStartingCostume()
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

#if GAME_VERSION_1_53
            PrototypeId costumeProtoRef = avatarProto.GetStartingCostumeForPlatform(Game.PlatformType);
            player.UnlockCostume(costumeProtoRef);
            return player.HasCostumeUnlocked(costumeProtoRef);
#else
            Inventory costumeInventory = GetInventory(InventoryConvenienceLabel.Costume);
            if (!Verify.IsNotNull(costumeInventory)) return false;

            Inventory generalInventory = player.GetInventory(InventoryConvenienceLabel.General);
            if (!Verify.IsNotNull(generalInventory)) return false;

            Inventory deliveryBox = player.GetInventory(InventoryConvenienceLabel.DeliveryBox);
            if (!Verify.IsNotNull(deliveryBox)) return false;

            Inventory errorRecovery = player.GetInventory(InventoryConvenienceLabel.ErrorRecovery);
            if (!Verify.IsNotNull(errorRecovery)) return false;

            PrototypeId startingCostumeProtoRef = avatarProto.GetStartingCostumeForPlatform(Game.PlatformType);
            if (startingCostumeProtoRef == PrototypeId.Invalid)
                return true;

            ItemSpec itemSpec = Game.LootManager.CreateItemSpec(startingCostumeProtoRef, LootContext.CashShop, player);

            using var entitySettingsHandle = EntitySettingsPool.Get(out EntitySettings entitySettings);
            entitySettings.EntityRef = itemSpec.ItemProtoRef;
            entitySettings.ItemSpec = itemSpec;

            Item costume = Game.EntityManager.CreateEntity(entitySettings) as Item;
            if (!Verify.IsNotNull(costume, $"Failed to create starting costume for avatar [{this}]"))
                return false;

            InventoryResult result = costume.ChangeInventoryLocation(costumeInventory);

            if (result != InventoryResult.Success)
                result = costume.ChangeInventoryLocation(generalInventory);

            if (result != InventoryResult.Success)
                result = costume.ChangeInventoryLocation(deliveryBox);

            if (!Verify.IsTrue(result == InventoryResult.Success, LoggingLevel.Error, $"Failed to put costume [{costume}] into delivery box for avatar [{this}]"))
            {
                result = costume.ChangeInventoryLocation(errorRecovery);

                if (!Verify.IsTrue(result == InventoryResult.Success, LoggingLevel.Error, $"Failed to put costume [{costume}] into error recovery for avatar [{this}]"))
                {
                    costume.Destroy();
                    return false;
                }
            }

            return true;
#endif
        }

        #endregion

        #region Loot

        // NOTE: All these stacking functions are very copy-pasted, but that's client-accurate

        // Experience

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public float GetMissionXPMultiplier(TuningTable tuningTable, int level)
        {
            if (IsInWorld == false)
                return 0f;

            TuningPrototype tuningProto = tuningTable.Prototype;
            if (!Verify.IsNotNull(tuningProto)) return 0f;

            Curve pctXPFromLevelDeltaCurve = GameDatabase.AdvancementGlobalsPrototype.PctXPFromLevelDeltaCurve.AsCurve();
            if (!Verify.IsNotNull(pctXPFromLevelDeltaCurve)) return 0f;

            Curve playerXPByDifficultyIndex = tuningProto.PlayerXPByDifficultyIndexCurve.AsCurve();
            if (!Verify.IsNotNull(playerXPByDifficultyIndex)) return 0f;

            float multiplier = pctXPFromLevelDeltaCurve.GetAt(level - CharacterLevel);
            multiplier *= tuningProto.PctXPMultiplier;
            multiplier *= playerXPByDifficultyIndex.GetAt(tuningTable.DifficultyIndex);

            if (Game.CustomGameOptions.DisableMissionXPBonuses == false)
                multiplier *= GetAvatarXPMultiplier();

            multiplier *= GetPartyXPMultiplier(tuningProto);
            multiplier *= GetLiveTuningXPMultiplier();
            return multiplier;
        }
#else
        public float GetMissionXPMultiplier(DifficultyTable difficultyTable, int level)
        {
            if (IsInWorld == false)
                return 0f;

            DifficultyPrototype difficultyProto = difficultyTable.Prototype;
            if (!Verify.IsNotNull(difficultyProto)) return 0f;

            Curve pctXPFromLevelDeltaCurve = GameDatabase.AdvancementGlobalsPrototype.PctXPFromLevelDeltaCurve.AsCurve();
            if (!Verify.IsNotNull(pctXPFromLevelDeltaCurve)) return 0f;

            Curve playerXPByDifficultyIndex = difficultyProto.PlayerXPByDifficultyIndexCurve.AsCurve();
            if (!Verify.IsNotNull(playerXPByDifficultyIndex)) return 0f;

            float multiplier = pctXPFromLevelDeltaCurve.GetAt(level - CharacterLevel);
            multiplier *= difficultyProto.PctXPMultiplier;
            multiplier *= playerXPByDifficultyIndex.GetAt(difficultyTable.DifficultyIndex);

            if (Game.CustomGameOptions.DisableMissionXPBonuses == false)
                multiplier *= GetAvatarXPMultiplier();

            multiplier *= GetPartyXPMultiplier(difficultyProto);
            multiplier *= GetLiveTuningXPMultiplier();
            return multiplier;
        }
#endif

        public float GetAvatarXPMultiplier()
        {
            float multiplier = 1f;

            multiplier += Properties[PropertyEnum.ExperienceBonusPct];
            multiplier += Properties[PropertyEnum.ExperienceBonusAvatarSynergy];
            multiplier += GetStackingExperienceBonusPct(Properties);

            return MathF.Max(-1f, multiplier);
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public float GetPartyXPMultiplier(TuningPrototype difficultyProto)
#else
        public float GetPartyXPMultiplier(DifficultyPrototype difficultyProto)
#endif
        {
            Party party = Party;
            if (party == null)
                return 1f;

            CurveId curveRef = party.Type == GroupType.GroupType_Raid ? difficultyProto.PctXPFromRaid : difficultyProto.PctXPFromParty;
            Curve curve = curveRef.AsCurve();
            if (!Verify.IsNotNull(curve)) return 1f;

            float multiplier = 1f + curve.GetAt(CharacterLevel);
            multiplier += Math.Max(LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_PartyXPBonusPct) - 1f, 0f);
            return MathF.Max(multiplier, 0f);
        }

        public float GetLiveTuningXPMultiplier()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return 0f;

            RegionPrototype regionProto = Region?.Prototype;
            if (!Verify.IsNotNull(regionProto)) return 0f;

            bool canUseLiveTuneBonuses = player.CanUseLiveTuneBonuses();

            float avatarMultiplier = 1f;
            if (canUseLiveTuneBonuses || LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_RespectLevelForAvatarXP) == 0f)
                avatarMultiplier = LiveTuningManager.GetLiveAvatarTuningVar(AvatarPrototype, AvatarEntityTuningVar.eAETV_BonusXPPct);

            float regionMultiplier = 1f;
            if (canUseLiveTuneBonuses || LiveTuningManager.GetLiveGlobalTuningVar(GlobalTuningVar.eGTV_RespectLevelForRegionXP) == 0f)
                regionMultiplier = LiveTuningManager.GetLiveRegionTuningVar(regionProto, RegionTuningVar.eRT_BonusXPPct);

            return avatarMultiplier * regionMultiplier;
        }

        public static float GetStackingExperienceBonusPct(PropertyCollection properties)
        {
            float stackingExperienceBonusPct = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.ExperienceBonusStackCount))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                int stackCount = kvp.Value;
                float multiplier = GetStackingExperienceBonusMultiplier(properties, powerProtoRef);

                stackingExperienceBonusPct += GetStackingExperienceBonusPct(stackCount) * multiplier;
            }

            return stackingExperienceBonusPct;
        }

        public static float GetStackingExperienceBonusPct(int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            Curve curve = GameDatabase.GlobalsPrototype.ExperienceBonusCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static float GetStackingExperienceBonusMultiplier(PropertyCollection properties, PrototypeId powerProtoRef)
        {
            float multiplier = 1f;

            if (powerProtoRef == PrototypeId.Invalid)
                return multiplier;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.ExperienceBonusStackingMult, powerProtoRef))
            {
                multiplier = kvp.Value;
                break;
            }

            return multiplier;
        }

        // Rarity

        public static float GetStackingLootBonusRarityPct(PropertyCollection properties)
        {
            float stackingLootBonusRarityPct = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusRarityStackCount))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                int stackCount = kvp.Value;
                float multiplier = GetStackingLootBonusRarityMultiplier(properties, powerProtoRef);

                stackingLootBonusRarityPct += GetStackingLootBonusRarityPct(stackCount) * multiplier;
            }

            return stackingLootBonusRarityPct;
        }

        public static float GetStackingLootBonusRarityPct(int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            Curve curve = GameDatabase.LootGlobalsPrototype.LootBonusRarityCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static float GetStackingLootBonusRarityMultiplier(PropertyCollection properties, PrototypeId powerProtoRef)
        {
            float multiplier = 1f;

            if (powerProtoRef == PrototypeId.Invalid)
                return multiplier;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusRarityStackingMult, powerProtoRef))
            {
                multiplier = kvp.Value;
                break;
            }

            return multiplier;
        }

        // Special

        public static float GetStackingLootBonusSpecialPct(PropertyCollection properties)
        {
            float stackingLootBonusSpecialPct = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusSpecialStackCount))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                int stackCount = kvp.Value;
                float multiplier = GetStackingLootBonusSpecialMultiplier(properties, powerProtoRef);

                stackingLootBonusSpecialPct += GetStackingLootBonusSpecialPct(stackCount) * multiplier;
            }

            return stackingLootBonusSpecialPct;
        }

        public static float GetStackingLootBonusSpecialPct(int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            Curve curve = GameDatabase.LootGlobalsPrototype.LootBonusSpecialCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static float GetStackingLootBonusSpecialMultiplier(PropertyCollection properties, PrototypeId powerProtoRef)
        {
            float multiplier = 1f;

            if (powerProtoRef == PrototypeId.Invalid)
                return multiplier;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusSpecialStackingMult, powerProtoRef))
            {
                multiplier = kvp.Value;
                break;
            }

            return multiplier;
        }

        // Flat Credits

        public static int GetFlatCreditsBonus(PropertyCollection properties)
        {
            int flatCreditsBonus = properties[PropertyEnum.LootBonusCreditsFlat];
            flatCreditsBonus += (int)GetStackingFlatCreditsBonus(properties);
            return flatCreditsBonus;
        }

        public static float GetStackingFlatCreditsBonus(PropertyCollection properties)
        {
            float stackingFlatCreditsBonus = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusCreditsStackCount))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                int stackCount = kvp.Value;
                float multiplier = GetStackingFlatCreditsBonusMultiplier(properties, powerProtoRef);

                stackingFlatCreditsBonus += GetStackingFlatCreditsBonus(stackCount) * multiplier;
            }

            return stackingFlatCreditsBonus;
        }

        public static float GetStackingFlatCreditsBonus(int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            Curve curve = GameDatabase.LootGlobalsPrototype.LootBonusFlatCreditsCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static float GetStackingFlatCreditsBonusMultiplier(PropertyCollection properties, PrototypeId powerProtoRef)
        {
            float multiplier = 1f;

            if (powerProtoRef == PrototypeId.Invalid)
                return multiplier;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusCreditsStackingMult, powerProtoRef))
            {
                multiplier = kvp.Value;
                break;
            }

            return multiplier;
        }

        // Currency

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        public static float GetStackingCurrencyBonusPct(PropertyCollection properties, CurrencyPrototype currencyProto)
        {
            float stackingCurrencyBonusPct = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusCurrencyStackCount, currencyProto.DataRef))
                stackingCurrencyBonusPct += GetStackingCurrencyBonusPct(currencyProto, kvp.Value);

            return stackingCurrencyBonusPct;
        }

        private static float GetStackingCurrencyBonusPct(CurrencyPrototype currencyProto, int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            CurveId curveRef = currencyProto.LootBonusPctCurve;
            if (curveRef == CurveId.Invalid)
                return 0f;

            Curve curve = curveRef.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static int GetStackingFlatCurrencyBonus(PropertyCollection properties, CurrencyPrototype currencyProto)
        {
            int stackingFlatCurrencyBonus = 0;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.LootBonusCurrencyStackCount, currencyProto.DataRef))
                stackingFlatCurrencyBonus += GetStackingFlatCurrencyBonus(currencyProto, kvp.Value);

            return stackingFlatCurrencyBonus;
        }

        private static int GetStackingFlatCurrencyBonus(CurrencyPrototype currencyProto, int stackCount)
        {
            if (stackCount <= 0)
                return 0;

            CurveId curveRef = currencyProto.LootBonusFlatCurve;
            if (curveRef == CurveId.Invalid)
                return 0;

            Curve curve = curveRef.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0;

            return curve.GetIntAt(stackCount);
        }
#endif

        // Orb Aggro Range

        public static float GetOrbAggroRangeBonusPct(PropertyCollection properties)
        {
            float orbAggroRangePctBonus = properties[PropertyEnum.OrbAggroRangePctBonus];
            orbAggroRangePctBonus += GetStackingOrbAggroRangeBonusPct(properties);
            return MathF.Max(-1f, orbAggroRangePctBonus);
        }

        public static float GetStackingOrbAggroRangeBonusPct(PropertyCollection properties)
        {
            float stackingOrbAggroRangeBonus = 0f;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.OrbAggroRangeBonusStackCount))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId powerProtoRef);
                int stackCount = kvp.Value;
                float multiplier = GetStackingOrbAggroRangeBonusMultiplier(properties, powerProtoRef);

                stackingOrbAggroRangeBonus += GetStackingOrbAggroRangeBonusPct(stackCount) * multiplier;
            }

            return stackingOrbAggroRangeBonus;
        }

        public static float GetStackingOrbAggroRangeBonusPct(int stackCount)
        {
            if (stackCount <= 0)
                return 0f;

            Curve curve = GameDatabase.AIGlobalsPrototype.OrbAggroRangeBonusCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0f;

            return curve.GetAt(stackCount);
        }

        public static float GetStackingOrbAggroRangeBonusMultiplier(PropertyCollection properties, PrototypeId powerProtoRef)
        {
            float multiplier = 1f;

            if (powerProtoRef == PrototypeId.Invalid)
                return multiplier;

            foreach (var kvp in properties.IteratePropertyRange(PropertyEnum.OrbAggroRangeBonusStackingMult, powerProtoRef))
            {
                multiplier = kvp.Value;
                break;
            }

            return multiplier;
        }

        #endregion

        #region Mission Reward Properties

        public bool AdjustMissionRewardProperty(PropertyId propertyId, int delta, PrototypeId missionProtoRef)
        {
            if (!Verify.IsTrue(delta > 0)) return false;

            if (ValidatePropertyRewardingMission(missionProtoRef) == false)
                return false;

            Properties.AdjustProperty(delta, propertyId);
            return true;
        }

        public bool AdjustMissionRewardProperty(PropertyId propertyId, float delta, PrototypeId missionProtoRef)
        {
            if (!Verify.IsTrue(delta > 0f)) return false;

            if (ValidatePropertyRewardingMission(missionProtoRef) == false)
                return false;

            Properties.AdjustProperty(delta, propertyId);
            return true;
        }

        private void RestoreMissionRewardProperties(Player player)
        {
            using var rewardPropsHandle = ListPool<PropertyId>.Get(out List<PropertyId> rewardProps);

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.MissionRewardReceived))
                rewardProps.Add(kvp.Key);

            foreach (var kvp in player.Properties.IteratePropertyRange(PropertyEnum.MissionRewardReceived))
                rewardProps.Add(kvp.Key);

            foreach (PropertyId propId in rewardProps)
            {
                Property.FromParam(propId, 0, out PrototypeId missionProtoRef);
                RestoreMissionRewardProperties(player, missionProtoRef);
            }
        }

        private bool RestoreMissionRewardProperties(Player player, PrototypeId missionProtoRef)
        {
            if (!Verify.IsTrue(missionProtoRef != PrototypeId.Invalid)) return false;

            MissionPrototype missionProto = missionProtoRef.As<MissionPrototype>();
            if (!Verify.IsNotNull(missionProto)) return false;

            if (missionProto.HasPropertyRewards == false)
                return false;

            bool result = false;

            using var lootSummaryHandle = LootResultSummaryPool.Get(out LootResultSummary lootSummary);

            if (Mission.RollLootSummaryForPrototype(player, this, missionProto, missionProto.Rewards, (int)missionProto.Level, 1, lootSummary, true))
            {
                LootType lootTypes = lootSummary.Types;

                if (lootTypes.HasFlag(LootType.HealthBonus))
                {
                    bool restored = AdjustMissionRewardProperty(PropertyEnum.HealthAddBonus, lootSummary.HealthBonus, missionProtoRef);
                    Verify.IsTrue(restored, $"Failed to restore HealthBonus reward for avatar [{this}]");
                }

                if (lootTypes.HasFlag(LootType.EnduranceBonus))
                {
                    foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
                    {
                        ManaType manaType = primaryManaBehaviorProto.ManaType;
                        bool restored = AdjustMissionRewardProperty(new(PropertyEnum.EnduranceAddBonus, manaType), (float)lootSummary.EnduranceBonus, missionProtoRef);
                        Verify.IsTrue(restored, $"Failed to restore EnduranceBonus reward for mana type {manaType} for avatar [{this}]");
                    }
                }

                if (lootTypes.HasFlag(LootType.PowerPoints))
                {
                    bool restored = AdjustMissionRewardProperty(PropertyEnum.AvatarPowerPointsBonus, lootSummary.PowerPoints, missionProtoRef);
                    Verify.IsTrue(restored, $"Failed to restore PowerPoints reward for avatar [{this}]");
                }
            }

            return result;
        }

        private static bool ValidatePropertyRewardingMission(PrototypeId missionProtoRef)
        {
            if (!Verify.IsTrue(missionProtoRef != PrototypeId.Invalid)) return false;

            MissionPrototype missionProto = missionProtoRef.As<MissionPrototype>();
            if (!Verify.IsNotNull(missionProto)) return false;
            if (!Verify.IsTrue(missionProto is not OpenMissionPrototype)) return false;

            return true;
        }

        #endregion

        #region Team-Ups

        public void SelectTeamUpAgent(PrototypeId teamUpProtoRef)
        {
            if (Game.GameOptions.TeamUpSystemEnabled == false || IsInWorld == false) return;

            if (teamUpProtoRef == PrototypeId.Invalid || IsTeamUpAgentUnlocked(teamUpProtoRef) == false) return;
            var teamUpProto = GameDatabase.GetPrototype<WorldEntityPrototype>(teamUpProtoRef);
            if (teamUpProto.IsLiveTuningEnabled() == false) return;

            Agent oldTeamUp = CurrentTeamUpAgent;
            if (oldTeamUp != null)
                if (oldTeamUp.IsInWorld || oldTeamUp.PrototypeDataRef == teamUpProtoRef) return;

            Properties[PropertyEnum.AvatarTeamUpAgent] = teamUpProtoRef;
            Player player = GetOwnerOfType<Player>();
            player.Properties[PropertyEnum.AvatarLibraryTeamUp, 0, Prototype.DataRef] = teamUpProtoRef;

            if (oldTeamUp != null)
            {
                oldTeamUp.AssignTeamUpAgentPowers();
                oldTeamUp.RemoveTeamUpAffixesFromAvatar(this);
            }

            var currentTeamUp = CurrentTeamUpAgent;
            if (currentTeamUp == null) return;

            SetOwnerTeamUpAgent(currentTeamUp);
            currentTeamUp.AssignTeamUpAgentPowers();
            currentTeamUp.ApplyTeamUpAffixesToAvatar(this);
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            currentTeamUp.SetTeamUpsAtMaxLevel(player);
#endif

            // event PlayerActivatedTeamUpGameEvent not used in missions
        }

        public void SummonTeamUpAgent(TimeSpan duration)
        {
            if (Game.GameOptions.TeamUpSystemEnabled == false) return;
            if (IsInWorld == false) return;

            Agent teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent == null || teamUpAgent.IsLiveTuningEnabled == false) return;

            if (teamUpAgent.IsInWorld) 
            {
                if (teamUpAgent.IsDead == false) return;
                else DespawnTeamUpAgent();
            }

            // schedule Dissmiss event
            if (_dismissTeamUpAgentEvent.IsValid) return;

            var scheduler = Game.GameEventScheduler;
            if (scheduler == null) return;
            scheduler.CancelEvent(_dismissTeamUpAgentEvent);

            if (duration > TimeSpan.Zero && teamUpAgent.IsPermanentTeamUpStyle() == false)
                ScheduleEntityEvent(_dismissTeamUpAgentEvent, duration);

            SetTeamUpAgentDuration(true, Game.CurrentTime, duration);

            SpawnTeamUpAgent(true);

            TryActivateOnSummonPetProcs(teamUpAgent);
        }

        private void SpawnTeamUpAgent(bool newOnServer)
        {
            Agent teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent == null) return;

            // Resurrect or restore team-up health
            if (teamUpAgent.IsDead)
                teamUpAgent.Resurrect();
            else
                teamUpAgent.Properties[PropertyEnum.Health] = teamUpAgent.Properties[PropertyEnum.HealthMax];

            teamUpAgent.RevealEquipmentToOwner();
            teamUpAgent.SetAsPersistent(this, newOnServer);
            teamUpAgent.AssignTeamUpAgentPowers();
            teamUpAgent.SetSummonedAllianceOverride(Alliance);
        }

        private bool RespawnTeamUpAgent()
        {
            if (IsInWorld == false) return false;
            var teamUp = CurrentTeamUpAgent;
            if (teamUp == null || teamUp.IsInWorld) return false;
            if (Properties[PropertyEnum.AvatarTeamUpIsSummoned] == false) return false;

            var scheduler = Game.GameEventScheduler;
            if (scheduler == null) return false;
            scheduler.CancelEvent(_dismissTeamUpAgentEvent);

            TimeSpan duration = Properties[PropertyEnum.AvatarTeamUpDuration];
            if (duration > TimeSpan.Zero && teamUp.IsPermanentTeamUpStyle() == false)
            {
                TimeSpan startTime = Properties[PropertyEnum.AvatarTeamUpStartTime];
                TimeSpan time = duration - (Game.CurrentTime - startTime);

                if (time <= TimeSpan.Zero)
                {
                    ResetTeamUpAgentDuration();
                    return false;
                }
                ScheduleEntityEvent(_dismissTeamUpAgentEvent, time);
            }
            SpawnTeamUpAgent(false);
            return true;
        }

        private void DespawnTeamUpAgent()
        {
            var teamup = CurrentTeamUpAgent;
            if (teamup == null) return;

            if (teamup.IsInWorld) teamup.ExitWorld();
            else teamup.SetDormant(true);
        }

        public void DismissTeamUpAgent(bool reset)
        {
            if (IsInWorld == false) return;

            if (reset) ResetTeamUpAgentDuration();

            Agent teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent == null) return;

            if (teamUpAgent.IsAliveInWorld)
            {
                bool isSummoned = Properties[PropertyEnum.AvatarTeamUpIsSummoned];
                TimeSpan startTime = Properties[PropertyEnum.AvatarTeamUpStartTime];
                TimeSpan duration = Properties[PropertyEnum.AvatarTeamUpDuration];

                teamUpAgent.Kill();

                if (reset == false) 
                    SetTeamUpAgentDuration(isSummoned, startTime, duration);
            }
            else
            {
                DespawnTeamUpAgent();
            }
        }

        private void SetTeamUpAgentDuration(bool isSummoned, TimeSpan startTime, TimeSpan duration)
        {
            Properties[PropertyEnum.AvatarTeamUpIsSummoned] = isSummoned;
            Properties[PropertyEnum.AvatarTeamUpStartTime] = startTime;
            Properties[PropertyEnum.AvatarTeamUpDuration] = duration;
        }

        public void ResetTeamUpAgentDuration()
        {
            Properties.RemoveProperty(PropertyEnum.AvatarTeamUpIsSummoned);
            Properties.RemoveProperty(PropertyEnum.AvatarTeamUpStartTime);
            Properties.RemoveProperty(PropertyEnum.AvatarTeamUpDuration);
        }

        public void SetOwnerTeamUpAgent(Agent teamUpAgent)
        {
            Properties[PropertyEnum.AvatarTeamUpAgentId] = teamUpAgent.Id;
            teamUpAgent.Properties[PropertyEnum.TeamUpOwnerId] = Id;
            teamUpAgent.Properties[PropertyEnum.PowerUserOverrideID] = Id;

            teamUpAgent.CombatLevel = CombatLevel;
        }

        public bool IsTeamUpAgentUnlocked(PrototypeId teamUpProtoRef)
        {
            return GetTeamUpAgent(teamUpProtoRef) != null;
        }

        public Agent GetTeamUpAgent(PrototypeId teamUpProtoRef)
        {
            if (teamUpProtoRef == PrototypeId.Invalid) return null;
            Player player = GetOwnerOfType<Player>();
            return player?.GetTeamUpAgent(teamUpProtoRef);
        }

        public void OnEnteredWorldTeamUpAgent()
        {
            var player = GetOwnerOfType<Player>();
            player?.UpdateScoringEventContext();
        }

        public void OnExitedWorldTeamUpAgent(Agent teamUpAgent)
        {
            var player = GetOwnerOfType<Player>();
            if (player == null) return;

            var scheduler = Game?.GameEventScheduler;
            if (scheduler == null) return;
            scheduler.CancelEvent(_dismissTeamUpAgentEvent);

            teamUpAgent.AssignTeamUpAgentPowers();
            teamUpAgent.SetDormant(true);

            player.UpdateScoringEventContext();
        }

        public void TryTeamUpStyleSelect(uint styleIndex)
        {
            var scheduler = Game?.GameEventScheduler;
            if (scheduler == null) return;

            var teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent == null) return;

            if (teamUpAgent.Prototype is not AgentTeamUpPrototype teamUpProto) return;
            if (teamUpProto.Styles.IsNullOrEmpty()) return;
            if (styleIndex < 0 || styleIndex >= teamUpProto.Styles.Length) return;

            if (styleIndex == teamUpAgent.Properties[PropertyEnum.TeamUpStyle]) return;

            bool oldStyle = teamUpAgent.IsPermanentTeamUpStyle();
            teamUpAgent.Properties[PropertyEnum.TeamUpStyle] = styleIndex;
            bool newStyle = teamUpAgent.IsPermanentTeamUpStyle();
            teamUpAgent.AssignTeamUpAgentPowers();

            if (newStyle)
            {
                scheduler.CancelEvent(_dismissTeamUpAgentEvent);
            }
            else if (oldStyle && IsInWorld)
            {
                TimeSpan duration = Properties[PropertyEnum.AvatarTeamUpDuration];
                if (duration > TimeSpan.Zero)
                {
                    Properties[PropertyEnum.AvatarTeamUpStartTime] = Game.CurrentTime;
                    scheduler.CancelEvent(_dismissTeamUpAgentEvent);
                    ScheduleEntityEvent(_dismissTeamUpAgentEvent, duration);
                }
            }
        }

        #endregion

        #region PersistentAgents

        private Agent GetCurrentVanityPet()
        {
            KeywordGlobalsPrototype keywordGlobals = GameDatabase.KeywordGlobalsPrototype;
            if (!Verify.IsNotNull(keywordGlobals)) return null;

            foreach (WorldEntity summoned in new SummonedEntityIterator(this))
            {
                if (summoned is Agent pet && pet.HasKeyword(keywordGlobals.VanityPetKeyword))
                    return pet;
            }

            return null;
        }

        private void RespawnPersistentAgents()
        {
            if (RespawnTeamUpAgent() == false)
            {
                var teamUpAgent = CurrentTeamUpAgent;
                if (teamUpAgent != null)
                {
                    SetOwnerTeamUpAgent(teamUpAgent);
                    teamUpAgent.AssignTeamUpAgentPowers();
                }
            }

            var controlledInventory = ControlledInventory;
            if (controlledInventory != null && controlledInventory.Count > 1)
                RemoveControlledAgentsFromInventory();

            if (ControlledAgentHasSummonDuration() == false)
                SummonControlledAgentWithDuration();

            if (IsInTown() == false) SetSummonWithLifespanRemaining();
        }

        private void DespawnPersistentAgents()
        {
            DespawnTeamUpAgent();
            DespawnControlledAgent();
            ResetSummonWithLifespanRemaining();
        }

        private void SetSummonWithLifespanRemaining()
        {
            foreach (var summoned in new SummonedEntityIterator(this))
                if (summoned.Properties[PropertyEnum.SummonedEntityIsRegionPersisted])
                {
                    summoned.SetAsPersistent(this, false);
                    summoned.Properties[PropertyEnum.DetachOnContainerDestroyed] = true;

                    var lifespan = TimeSpan.FromMilliseconds((int)summoned.Properties[PropertyEnum.SummonLifespanRemainingMS]);
                    if (lifespan > TimeSpan.Zero)
                    {
                        summoned.ResetLifespan(lifespan);
                        summoned.Properties.RemoveProperty(PropertyEnum.SummonLifespanRemainingMS);
                    }
                }
        }

        private void ResetSummonWithLifespanRemaining()
        {
            foreach (var summoned in new SummonedEntityIterator(this))
                if (summoned.Properties[PropertyEnum.SummonedEntityIsRegionPersisted])
                {
                    var lifespan = summoned.GetRemainingLifespan();
                    if (lifespan > TimeSpan.Zero)
                    {
                        summoned.Properties[PropertyEnum.SummonLifespanRemainingMS] = (long)lifespan.TotalMilliseconds;
                    }
                    summoned.Properties[PropertyEnum.DetachOnContainerDestroyed] = false;
                    summoned.ExitWorld();
                }
        }

        public void SummonControlledAgentWithDuration()
        {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (HasControlPowerEquipped() == false) return;
#endif

            var scheduler = Game.GameEventScheduler;
            if (scheduler == null) return;

            var controlled = ControlledAgent;
            if (controlled == null) return;

            var aiGlobals = GameDatabase.AIGlobalsPrototype;

            if (controlled.HasKeyword(aiGlobals.CantBeControlledKeyword))
            {
                RemoveControlledAgentFromInventory(controlled);
                KillControlledAgent(controlled, KillFlags.None);
            }
            else
            {
                controlled.Properties[PropertyEnum.AIMasterAvatarDbGuid] = DatabaseUniqueId;
                controlled.SetAsPersistent(this, false);

                if (ControlledAgentHasSummonDuration())
                {
                    scheduler.CancelEvent(_despawnControlledEvent);
                    var duration = TimeSpan.FromMilliseconds(aiGlobals.ControlledAgentSummonDurationMS);
                    ScheduleEntityEvent(_despawnControlledEvent, duration);
                }
            }
        }

        private void DespawnControlledAgent()
        {
            var scheduler = Game?.GameEventScheduler;
            if (scheduler == null) return;

            scheduler.CancelEvent(_despawnControlledEvent);

            var controlled = ControlledAgent;
            if (controlled == null) return;

            controlled.KillSummonedOnOwnerDeath();
            controlled.ExitWorld();
        }

        public void RemoveAndKillControlledAgent()
        {
            var controlled = ControlledAgent;
            if (controlled == null) return;

            if (controlled.IsDestroyed || controlled.TestStatus(EntityStatus.PendingDestroy)) return;

            RemoveControlledAgentFromInventory(controlled);
            KillControlledAgent(controlled, KillFlags.Release);
        }

        private void KillControlledAgent(Agent controlled, KillFlags killFlags)
        {
            if (controlled.IsDestroyed || controlled.TestStatus(EntityStatus.PendingDestroy)) return;
            if (controlled.IsAliveInWorld)
            {
                if (killFlags.HasFlag(KillFlags.Release))
                    TryActivateOnControlledEntityReleasedProcs(controlled);

                controlled.Kill(null, killFlags);
            }
            else
            {
                controlled.Destroy();
            }
        }

        private bool ControlledAgentHasSummonDuration()
        {
            var controlledAgent = ControlledAgent;
            return controlledAgent != null && controlledAgent.Properties.HasProperty(PropertyEnum.ControlledAgentHasSummonDur);
        }

        private void RemoveControlledAgentsFromInventory()
        {
            using var destroyListHandle = ListPool<Agent>.Get(out List<Agent> destroyList);

            var manager = Game.EntityManager;
            foreach (var entry in ControlledInventory)
            {
                var controlled = manager.GetEntity<Agent>(entry.Id);
                if (controlled == null) continue;
                destroyList.Add(controlled);
            }

            foreach (var controlled in destroyList)
                if (controlled.IsDestroyed == false && controlled.TestStatus(EntityStatus.PendingDestroy) == false)
                {
                    RemoveControlledAgentFromInventory(controlled);
                    controlled.Destroy();
                }
        }

        private void RemoveControlledAgentFromInventory(Agent controlled)
        {
            if (controlled.IsOwnedBy(Id) == false) return;
            if (controlled.IsDestroyed || controlled.TestStatus(EntityStatus.PendingDestroy)) return;

            controlled.Properties.RemoveProperty(PropertyEnum.AIMasterAvatarDbGuid);

            if (controlled.InventoryLocation.IsValid)
                controlled.ChangeInventoryLocation(null);
        }

        public Agent GetControlledAgent()
        {
            Agent controlledAgent = null;

            Inventory controlledInventory = ControlledInventory;
            if (controlledInventory != null)
            {
                Verify.IsTrue(controlledInventory.Count <= 1, $"Avatar has multiple controlled entities! Avatar: {this}");

                ulong controlledId = controlledInventory.GetAnyEntity();
                if (controlledId != InvalidId)
                {
                    controlledAgent = Game.EntityManager.GetEntity<Agent>(controlledId);
                    Verify.IsNotNull(controlledAgent);
                }
            }

            return controlledAgent;
        }

        public bool SetControlledAgent(Agent controlled)
        {
            var controlledInventory = ControlledInventory;
            if (controlledInventory == null) return false;

            RemoveAndKillControlledAgent();

            if (controlledInventory.Count > 0) return false;

            // Trigger entity Death event for controlled
            var player = GetOwnerOfType<Player>();
            Region?.EntityDeadEvent.Invoke(new(controlled, this, player));

            controlled.Properties[PropertyEnum.AIMasterAvatarDbGuid] = DatabaseUniqueId;

            controlled.AwardKillLoot(this, KillFlags.None, this);
            controlled.SpawnSpec?.Defeat(this, true);

            controlled.DestroyEntityActionComponent();
            controlled.CancelDestroyEvent();

            var keywordSummonDuration = GameDatabase.KeywordGlobalsPrototype.ControlledSummonDurationKeyword;
            if (keywordSummonDuration == null) return false;

            bool hasSummonDuration = controlled.HasConditionWithKeyword(keywordSummonDuration);

            if (controlled.IsDead && hasSummonDuration == false)
                controlled.Properties[PropertyEnum.Health] = controlled.Properties[PropertyEnum.HealthMax];

            controlled.SetControlledProperties(this);
            controlled.Properties[PropertyEnum.PowerUserOverrideID] = Id;
            controlled.CombatLevel = CombatLevel;

            var rankRef = controlled.Properties[PropertyEnum.Rank];
            var rankProto = GameDatabase.GetPrototype<RankPrototype>(rankRef);
            if (rankProto.IsRankChampionOrEliteOrMiniBoss)
                controlled.Properties[PropertyEnum.MobRankOverride] = rankRef;

            var result = controlled.ChangeInventoryLocation(controlledInventory);
            if (result == InventoryResult.Success)
            {
                ref InventoryLocation invLocation = ref controlled.InventoryLocation;
                var message = NetMessageInventoryMove.CreateBuilder()
                            .SetEntityId(controlled.Id)
                            .SetInvLocContainerEntityId(invLocation.ContainerId)
                            .SetInvLocInventoryPrototypeId((ulong)invLocation.InventoryRef)
                            .SetInvLocSlot(invLocation.Slot)
                            .SetRequiredNoOwnerOnClient(false)
                            .Build();
                Game.NetworkManager.SendMessageToInterested(message, this, AOINetworkPolicyValues.AOIChannelOwner);
            }
            else
            {
                controlled.Kill();
            }

            if (hasSummonDuration)
            {
                controlled.Properties[PropertyEnum.ControlledAgentHasSummonDur] = true;
                var scheduler = Game.GameEventScheduler;
                if (scheduler == null) return false;
                scheduler.CancelEvent(_despawnControlledEvent);
                ScheduleEntityEvent(_despawnControlledEvent, TimeSpan.Zero);
            }

            return result == InventoryResult.Success;
        }

        public int RemoveSummonedAgentsWithKeywords(float count, KeywordsMask keywordsMask)
        {
            int removed = 0;

            using var summonsHandle = ListPool<WorldEntity>.Get(out List<WorldEntity> summons);

            foreach (var summoned in new SummonedEntityIterator(this))
            {
                if (summoned.IsDead) continue;
                if (summoned.IsDestroyed || summoned.TestStatus(EntityStatus.PendingDestroy)) continue;

                if (summoned.KeywordsMask.TestAll(keywordsMask))
                {
                    summons.Add(summoned);
                    removed++;
                }

                if (removed != 0 && removed == count) break;
            }

            var killFlags = KillFlags.NoExp | KillFlags.NoLoot | KillFlags.NoDeadEvent;
            foreach (var summoned in summons)
                summoned.Kill(null, killFlags);

            return removed;
        }

        #endregion

        #region Synergies

        public bool UpdateAvatarSynergyCondition()
        {
            PrototypeId avatarSynergyConditionRef = GameDatabase.GlobalsPrototype.AvatarSynergyCondition;
            if (avatarSynergyConditionRef == PrototypeId.Invalid)
                return true;

            ConditionPrototype avatarSynergyConditionProto = avatarSynergyConditionRef.As<ConditionPrototype>();
            if (!Verify.IsNotNull(avatarSynergyConditionProto)) return false;

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            using var avatarSynergyPropertiesHandle = PropertyCollectionPool.Get(out PropertyCollection avatarSynergyProperties);

            // Ignoring avatar mode here
            foreach (var kvp in player.Properties.IteratePropertyRange(PropertyEnum.AvatarLibraryLevel, (int)AvatarMode.Normal))
            {
                int level = kvp.Value;

                Property.FromParam(kvp.Key, 1, out PrototypeId avatarProtoRef);
                if (Properties[PropertyEnum.AvatarSynergySelected, avatarProtoRef] == false)
                    continue;

                AvatarPrototype avatarProto = avatarProtoRef.As<AvatarPrototype>();
                if (!Verify.IsNotNull(avatarProto))
                    continue;

                bool canUseSynergy = false;
                foreach (AvatarSynergyEntryPrototype synergyProto in avatarProto.SynergyTable)
                {
                    AvatarSynergyEvalEntryPrototype evalSynergyProto = synergyProto as AvatarSynergyEvalEntryPrototype;
                    if (!Verify.IsNotNull(evalSynergyProto))
                        continue;

                    if (level < evalSynergyProto.Level)
                        continue;

                    canUseSynergy |= true;

                    if (evalSynergyProto.SynergyEval == null)
                        continue;

                    using var evalContextHandle = EvalContextDataPool.Get(out EvalContextData evalContext);
                    evalContext.SetVar_PropertyCollectionPtr(EvalContext.Default, avatarSynergyProperties);
                    evalContext.SetReadOnlyVar_PropertyCollectionPtr(EvalContext.Entity, Properties);

                    Eval.RunBool(evalSynergyProto.SynergyEval, evalContext);
                }

                if (canUseSynergy == false)
                    Properties.RemoveProperty(new(PropertyEnum.AvatarSynergySelected, avatarProtoRef));
            }

            // See if there is a synergy condition we don't know about
            if (_avatarSynergyConditionId == ConditionCollection.InvalidConditionId)
                _avatarSynergyConditionId = ConditionCollection.GetConditionIdByRef(avatarSynergyConditionRef);

            // Remove the existing synergy condition
            if (_avatarSynergyConditionId != ConditionCollection.InvalidConditionId)
            {
                ConditionCollection.RemoveCondition(_avatarSynergyConditionId);
                _avatarSynergyConditionId = ConditionCollection.InvalidConditionId;
            }

            // Add a new synergy condition
            Condition avatarSynergyCondition = ConditionCollection.AllocateCondition();
            if (avatarSynergyCondition.InitializeFromConditionPrototype(ConditionCollection.NextConditionId, Game,
                Id, Id, Id, avatarSynergyConditionProto, TimeSpan.Zero, avatarSynergyProperties))
            {
                ConditionCollection.AddCondition(avatarSynergyCondition);
                _avatarSynergyConditionId = avatarSynergyCondition.Id;
            }
            else
            {
                ConditionCollection.DeleteCondition(avatarSynergyCondition);
            }

            return true;
        }

        public bool UpdateAvatarSynergyExperienceBonus()
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            bool disableHeroSynergyBonusXP = player.GameplayOptions.GetOptionSetting(Options.GameplayOptionSetting.DisableHeroSynergyBonusXP) == 1;
#else
            bool disableHeroSynergyBonusXP = player.GameplayOptions.GetOptionSetting(Options.GameplayOptionSetting.DisableHeroSynergyBonusXP);
#endif

            if (disableHeroSynergyBonusXP)
            {
                Properties.RemoveProperty(PropertyEnum.ExperienceBonusAvatarSynergy);
                return true;
            }

            // Get requirements from advancement globals
            AdvancementGlobalsPrototype advancementGlobals = GameDatabase.AdvancementGlobalsPrototype;
#if GAME_VERSION_1_53 && PLATFORM_TYPE_PC
            Curve normalBonusCurve = advancementGlobals.LevelingDataPC.ExperienceBonusAvatarSynergy.AsCurve();
            Curve cappedBonusMaxCurve = advancementGlobals.LevelingDataPC.ExperienceBonusLevel60Synergy.AsCurve();
#else
            Curve normalBonusCurve = advancementGlobals.ExperienceBonusAvatarSynergy.AsCurve();
            Curve cappedBonusMaxCurve = advancementGlobals.ExperienceBonusLevel60Synergy.AsCurve();
#endif
            int originalMaxLevel = advancementGlobals.OriginalMaxLevel;

            float experienceBonus = 0f;
            int numLevelCappedAvatars = 0;

            // Ignoring avatar mode here
            foreach (var kvp in player.Properties.IteratePropertyRange(PropertyEnum.AvatarLibraryLevel, (int)AvatarMode.Normal))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId avatarProtoRef);
                if (!Verify.IsTrue(avatarProtoRef != PrototypeId.Invalid))
                    continue;

                // Level cap bonus is applied below based on the total number of capped avatars
                int level = player.GetMaxCharacterLevelAttainedForAvatar(avatarProtoRef);
                if (level < originalMaxLevel)
                    experienceBonus += normalBonusCurve.GetAt(level);
                else
                    numLevelCappedAvatars++;
            }

            experienceBonus += cappedBonusMaxCurve.GetAt(numLevelCappedAvatars);
#if GAME_VERSION_1_53 && PLATFORM_TYPE_PC
            experienceBonus = Math.Min(experienceBonus, advancementGlobals.LevelingDataPC.ExperienceBonusAvatarSynergyMax);
#else
            experienceBonus = Math.Min(experienceBonus, advancementGlobals.ExperienceBonusAvatarSynergyMax);
#endif

            Properties[PropertyEnum.ExperienceBonusAvatarSynergy] = experienceBonus;

            return true;
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private bool UpdateAvatarSynergyUnlocks(int oldLevel, int newLevel)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            // No synergies to unlock
            if (avatarProto.SynergyTable.IsNullOrEmpty())
                return true;

            foreach (AvatarSynergyEntryPrototype synergyProto in avatarProto.SynergyTable)
            {
                if (oldLevel < synergyProto.Level && newLevel >= synergyProto.Level)
                {
                    player.Properties[PropertyEnum.AvatarSynergyNewUnlock, PrototypeDataRef] = true;
                    break;
                }
            }

            return true;
        }
#endif

        #endregion

        #region Prestige

        public bool ResetMissions()
        {
            Logger.Trace($"ResetMissions(): [{this}]");

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            MissionManager missionManager = player.MissionManager;
            if (!Verify.IsNotNull(missionManager)) return false;

            RegionConnectionTargetPrototype targetProto = GameDatabase.GlobalsPrototype.DefaultStartTargetPrestigeRegion.As<RegionConnectionTargetPrototype>();
            if (!Verify.IsNotNull(targetProto)) return false;

            PrototypeId chapterProtoRef = GameDatabase.MissionGlobalsPrototype.InitialChapter;
            
            if (IsInWorld)
            {
                player.QueueLoadingScreen(targetProto.Region);
                ExitWorld();
            }

            Properties.RemoveProperty(PropertyEnum.LastTownRegion);

            player.RemoveBodysliderProperties();

            Verify.IsTrue(missionManager.ResetAvatarMissionsForStoryWarp(chapterProtoRef, true), $"Failed to reset missions for avatar [{this}]");

            player.ResetMapDiscoveryForStoryWarp();

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            teleporter.DifficultyTierRef = GameDatabase.GlobalsPrototype.DifficultyTierDefault;
#endif
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_StoryWarp);
            return teleporter.TeleportToTarget(targetProto.DataRef);
        }

        public bool ActivatePrestigeMode()
        {
            Logger.Trace($"ActivatePrestigeMode(): [{this}]");

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            RegionConnectionTargetPrototype targetProto = GameDatabase.GlobalsPrototype.DefaultStartTargetPrestigeRegion.As<RegionConnectionTargetPrototype>();
            if (!Verify.IsNotNull(targetProto)) return false;

            if (!Verify.IsTrue(CanActivatePrestigeMode())) return false;

            player.QueueLoadingScreen(targetProto.Region);

            // Clear transform mode
            PrototypeId currentTransformMode = CurrentTransformMode;
            if (currentTransformMode != PrototypeId.Invalid)
                OnTransformModeChange(PrototypeId.Invalid, currentTransformMode, false);

            // Exit
            ExitWorld();

            // Respec
            UnassignAllMappedPowers();

            int unlockedSpec = GetPowerSpecIndexUnlocked();
            for (int i = 0; i <= unlockedSpec; i++)
                RespecPowerSpec(i, PowersRespecReason.Prestige, true);

            // Adjust properties
            Properties.AdjustProperty(1, PropertyEnum.AvatarPrestigeLevel);
            Properties[PropertyEnum.NumberOfDeaths] = 0;
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            Properties.RemoveProperty(PropertyEnum.DifficultyTierPreference);
#endif

            // Get rid of controlled agents
            RemoveAndKillControlledAgent();

            // Reset level (this also removes equipment)
            InitializeLevel(1);
            ResetResources(false);

            // Loot!
            int prestigeLevel = PrestigeLevel;
            AwardPrestigeLoot(prestigeLevel);

            ResetMissions();

            player.ScheduleCommunityBroadcast();

            // Invoke achievement events
            PrestigeLevelPrototype prestigeLevelProto = GameDatabase.AdvancementGlobalsPrototype.GetPrestigeLevelPrototype(prestigeLevel);
            if (!Verify.IsNotNull(prestigeLevelProto)) return false;

            player.OnScoringEvent(new(ScoringEventType.AvatarPrestigeLevel, prestigeLevel));

            int avatarsAtPrestigeLevelCount = ScoringEvents.GetPlayerAvatarsAtPrestigeLevel(player, prestigeLevel);
            player.OnScoringEvent(new(ScoringEventType.AvatarsAtPrestigeLevel, prestigeLevelProto, avatarsAtPrestigeLevelCount));

            return true;
        }

        public bool IsAtMaxPrestigeLevel()
        {
            AdvancementGlobalsPrototype advancementProto = GameDatabase.AdvancementGlobalsPrototype;
            if (advancementProto == null) return false;
            return PrestigeLevel >= advancementProto.MaxPrestigeLevel;
        }

        public bool CanActivatePrestigeMode()
        {
            if (PartyId != InvalidId)
                return false;

            if (CharacterLevel < GetAvatarLevelCap())
                return false;

            if (IsAtMaxPrestigeLevel())
                return false;

            return IsInTown();
        }

        private bool CheckEquipmentRestrictions()
        {
            // This can be called during initialization before this avatar has a player
            Player player = GetOwnerOfType<Player>();
            if (player == null)
                return true;

            Inventory deliveryBox = player.GetInventory(InventoryConvenienceLabel.DeliveryBox);
            if (!Verify.IsNotNull(deliveryBox)) return false;

            Inventory errorRecovery = player.GetInventory(InventoryConvenienceLabel.ErrorRecovery);
            if (!Verify.IsNotNull(errorRecovery)) return false;

            EntityManager entityManager = Game.EntityManager;

            InventoryCollection inventoryCollection = player.InventoryCollection;

            foreach (Inventory inventory in new InventoryIterator(this, InventoryIterationFlags.Equipment))
            {
                Inventory.Enumerator enumerator = inventory.GetEnumerator();
                while (enumerator.MoveNext())
                {
                    Item item = entityManager.GetEntity<Item>(enumerator.Current.Id);
                    if (!Verify.IsNotNull(item))
                        continue;

                    if (inventory.PassesEquipmentRestrictions(item, out _) == InventoryResult.Success)
                        continue;

                    // Unequip items that don't pass the restrictions
                    InventoryResult result = InventoryResult.Invalid;

                    // General
                    inventoryCollection.GetInventoryForItem(item, InventoryCategory.PlayerGeneral, out Inventory general);
                    if (general != null)
                        result = item.ChangeInventoryLocation(general);

                    // Delivery Box
                    if (result != InventoryResult.Success)
                        result = item.ChangeInventoryLocation(deliveryBox);

                    // Error Recovery
                    if (result != InventoryResult.Success)
                        result = item.ChangeInventoryLocation(errorRecovery);

                    if (!Verify.IsTrue(result == InventoryResult.Success, $"Failed to remove equipped item [{item}] from avatar [{this}]"))
                        continue;

                    // Restart iteration on successful removal
                    enumerator = inventory.GetEnumerator();
                }
            }

            return true;
        }

        private bool AwardPrestigeLoot(int prestigeLevel)
        {
            PrestigeLevelPrototype prestigeLevelProto = GameDatabase.AdvancementGlobalsPrototype.GetPrestigeLevelPrototype(prestigeLevel);
            if (!Verify.IsNotNull(prestigeLevelProto)) return false;

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (Game.CustomGameOptions.UsePrestigeLootTable)
            {
                // Award loot from the prestige loot table (same as BIF boxes by default), it appears this was never fully implemented
                PrototypeId prestigeLootTableProtoRef = prestigeLevelProto.Reward;
                if (prestigeLootTableProtoRef != PrototypeId.Invalid)
                {
                    using var settingsHandle = LootInputSettingsPool.Get(out LootInputSettings settings);
                    settings.Initialize(LootContext.Initialization, player, null, 1);

                    using var tablesHandle = ListPool<(PrototypeId, LootActionType)>.Get(out List<(PrototypeId, LootActionType)> tables);
                    tables.Add((prestigeLootTableProtoRef, LootActionType.Give));

                    Game.LootManager.AwardLootFromTables(tables, settings, 1);
                }
            }
            else
#else
            if (prestigeLevelProto.GrantStartingCostume)
#endif
            {
                // Grant a copy of the starting costume, original behavior
                GiveStartingCostume();
            }

            return true;
        }

        // CUSTOM: Ultimate Prestige (reset cosmic prestige)

#if !GAME_VERSION_1_53
        public bool CanActivateUltimatePrestigeMode()
        {
            if (PartyId != InvalidId)
                return false;

            if (CharacterLevel < GetAvatarLevelCap())
                return false;

            if (IsAtMaxPrestigeLevel() == false)
                return false;

            return IsInTown();
        }
#endif

#if !GAME_VERSION_1_53
        public bool ActivateUltimatePrestigeMode()
        {
            Properties[PropertyEnum.AvatarPrestigeLevel] = 0;
            _ultimatePrestigeLevel++;
            Logger.Trace($"ActivateUltimatePrestigeMode(): [{this}] - {_ultimatePrestigeLevel}");
            return ActivatePrestigeMode();
        }
#endif

#if GAME_VERSION_1_53
        public bool IsOmegaPrestigeEnabled()
        {
            AvatarPrototype avatarProto = AvatarPrototype;
            if (!Verify.IsNotNull(avatarProto)) return false;

            return avatarProto.IsOmegaPrestigeEnabled();
        }
#endif

        #endregion

        #region Alternate Advancement

#if !GAME_VERSION_1_53
        // Omega

        public bool IsOmegaSystemUnlocked()
        {
            // Omega is unlocked per-avatar at level 30
            AdvancementGlobalsPrototype advGlobals = GameDatabase.AdvancementGlobalsPrototype;
            if (!Verify.IsNotNull(advGlobals)) return false;

            return CharacterLevel >= advGlobals.OmegaSystemLevelUnlock;
        }

        public int GetOmegaPointsSpentOnBonus(PrototypeId omegaBonusRef, bool getTempPoints)
        {
            if (getTempPoints)
            {
                int pointsSpent = Properties[PropertyEnum.OmegaSpecTemp, 0, omegaBonusRef];
                if (pointsSpent >= 0)
                    return pointsSpent;
            }

            return Properties[PropertyEnum.OmegaSpec, 0, omegaBonusRef];
        }

        public static int GetOmegaRankForPointCost(PrototypeId omegaBonusProtoRef, long points, out long remainder)
        {
            remainder = 0;

            OmegaBonusPrototype omegaBonusProto = omegaBonusProtoRef.As<OmegaBonusPrototype>();
            if (!Verify.IsNotNull(omegaBonusProto)) return 0;

            return ModRankFromPoints(omegaBonusProtoRef, points, out remainder);
        }

        public CanSetOmegaRankResult CanSetOmegaRank(PrototypeId omegaBonusProtoRef, int rank, bool checkTempPoints)
        {
            if (!Verify.IsTrue(omegaBonusProtoRef != PrototypeId.Invalid)) return CanSetOmegaRankResult.ErrorGeneric;
            if (!Verify.IsTrue(rank >= 0)) return CanSetOmegaRankResult.ErrorGeneric;

            if (IsOmegaSystemUnlocked() == false)
                return CanSetOmegaRankResult.ErrorLevelRequirement;

            if (rank > 0)
            {
                if (IsOmegaBonusPrerequisiteRequirementMet(omegaBonusProtoRef, checkTempPoints) == false)
                    return CanSetOmegaRankResult.ErrorPrerequisiteRequirement;
            }
            else
            {
                if (GameDataTables.Instance.OmegaBonusPostreqsTable.CanOmegaBonusBeRemoved(omegaBonusProtoRef, this, checkTempPoints) == false)
                    return CanSetOmegaRankResult.ErrorCannotRemove;
            }

            return CanSetOmegaRankResult.Success;
        }

        public bool IsOmegaBonusPrerequisiteRequirementMet(PrototypeId omegaBonusProtoRef, bool checkTempPoints)
        {
            if (!Verify.IsTrue(omegaBonusProtoRef != PrototypeId.Invalid)) return false;

            OmegaBonusPrototype omegaBonusProto = omegaBonusProtoRef.As<OmegaBonusPrototype>();
            if (!Verify.IsNotNull(omegaBonusProto)) return false;

            if (omegaBonusProto.Prerequisites.IsNullOrEmpty())
                return true;

            foreach (PrototypeId prereqBonusProtoRef in omegaBonusProto.Prerequisites)
            {
                // Any of the prereq bonuses is enough to satisfy this
                if (GetOmegaPointsSpentOnBonus(prereqBonusProtoRef, checkTempPoints) > 0)
                    return true;
            }

            return false;
        }

        public void OmegaPointAllocationCommit(NetMessageOmegaBonusAllocationCommit commitMessage)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return;

            Verify.IsTrue(OmegaPointAllocationClearTemporary() == false, $"[{this}] already had a pending allocation");

            using var setDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> setDict);

            // Set temp properties received from the client
            long pointsSpent = 0;

            for (int i = 0; i < commitMessage.AllocationsCount; i++)
            {
                NetMessageSelectOmegaBonus allocation = commitMessage.AllocationsList[i];

                PrototypeId omegaBonusProtoRef = (PrototypeId)allocation.OmegaBonusProtoRefID;

                // Get the prototype for validation
                OmegaBonusPrototype omegaBonusProto = omegaBonusProtoRef.As<OmegaBonusPrototype>();
                if (!Verify.IsNotNull(omegaBonusProto))
                    goto end;

                Properties[PropertyEnum.OmegaSpecTemp, 0, omegaBonusProtoRef] = allocation.Points;
                pointsSpent += GetOmegaPointsSpentOnBonus(omegaBonusProtoRef, true);
            }

            // Validate the spent number of points
            long omegaPoints = player.GetOmegaPoints();
            if (!Verify.IsTrue(pointsSpent <= omegaPoints, $"Number of points spent [{pointsSpent}] exceeds the total available number [{omegaPoints}] for [{this}]"))
                goto end;

            // Calculate rank for each bonus
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.OmegaSpecTemp))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId omegaBonusProtoRef);

                // The number of points received from the client should not have a remainder
                int rank = GetOmegaRankForPointCost(omegaBonusProtoRef, kvp.Value, out long remainder);
                if (!Verify.IsTrue(remainder == 0))
                    goto end;

                // Validate the rank
                CanSetOmegaRankResult result = CanSetOmegaRank(omegaBonusProtoRef, rank, true);
                if (!Verify.IsTrue(result == CanSetOmegaRankResult.Success, $"Rank validation failed for Omega bonus [{omegaBonusProtoRef.GetName()} on [{this}]"))
                    goto end;

                setDict[new(PropertyEnum.OmegaRankTemp, omegaBonusProtoRef)] = rank;
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;

            // Commit temporary allocation
            setDict.Clear();

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.OmegaSpecTemp))
            {
                Property.FromParam(kvp.Key, 1, out PrototypeId omegaBonusProtoRef);

                setDict[new(PropertyEnum.OmegaSpec, 0, omegaBonusProtoRef)] = kvp.Value;
                setDict[new(PropertyEnum.OmegaRank, omegaBonusProtoRef)] = Properties[PropertyEnum.OmegaRankTemp, omegaBonusProtoRef];
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;

            Properties[PropertyEnum.OmegaPointsSpent] = pointsSpent;

        // Clean up
        end:
            OmegaPointAllocationClearTemporary();
        }

        public void RespecOmegaBonus()
        {
            //PropertyEnum.OmegaRespecResult?
            Properties.RemovePropertyRange(PropertyEnum.OmegaRank);
            Properties.RemovePropertyRange(PropertyEnum.OmegaSpec);
            Properties.RemoveProperty(PropertyEnum.OmegaPointsSpent);
        }

        public void ApplyOmegaBonuses()
        {
            using var bonusListHandle = ListPool<(PrototypeId, int)>.Get(out List<(PrototypeId, int)> bonusList);

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.OmegaRank))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId omegaBonusProtoRef);
                int rank = kvp.Value;
                bonusList.Add((omegaBonusProtoRef, rank));
            }

            foreach (var bonus in bonusList)
                ModChangeModEffects(bonus.Item1, bonus.Item2);
        }

        private bool OmegaPointAllocationClearTemporary()
        {
            Properties.RemovePropertyRange(PropertyEnum.OmegaRankTemp);
            return Properties.RemovePropertyRange(PropertyEnum.OmegaSpecTemp);
        }

        private void InitializeOmegaBonuses()
        {
            using var setDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> setDict);

            // Omega bonus ranks are not persistent, so they need to be recalculated

            // Calculate rank for each bonus
            long pointsSpent = 0;

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.OmegaSpec))
            {
                long omegaSpec = kvp.Value;
                Property.FromParam(kvp.Key, 1, out PrototypeId omegaBonusProtoRef);

                int rank = GetOmegaRankForPointCost(omegaBonusProtoRef, kvp.Value, out long remainder);

                // Refund the remainder
                if (remainder != 0)
                {
                    omegaSpec -= remainder;
                    setDict[kvp.Key] = omegaSpec;
                }

                pointsSpent += omegaSpec;
                setDict[new(PropertyEnum.OmegaRank, omegaBonusProtoRef)] = rank;
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;

            Properties[PropertyEnum.OmegaPointsSpent] = pointsSpent;
        }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        // Infinity

        public bool IsInfinitySystemUnlocked()
        {
            // Infinity is unlocked account-wide at level 60
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            AdvancementGlobalsPrototype advGlobals = GameDatabase.AdvancementGlobalsPrototype;
            if (!Verify.IsNotNull(advGlobals)) return false;

            return player.Properties[PropertyEnum.PlayerMaxAvatarLevel] >= advGlobals.InfinitySystemUnlockLevel;
        }

        public long GetInfinityPointsSpentOnBonus(PrototypeId infinityGemBonusRef, bool getTempPoints)
        {
            if (getTempPoints)
            {
                long pointsSpent = Properties[PropertyEnum.InfinityPointsSpentTemp, infinityGemBonusRef];
                if (pointsSpent >= 0)
                    return pointsSpent;
            }

            return Properties[PropertyEnum.InfinityPointsSpentTemp, infinityGemBonusRef];
        }

        public static int GetInfinityRankForPointCost(PrototypeId infinityBonusProtoRef, long points, out long remainder)
        {
            remainder = 0;

            InfinityGemBonusPrototype infinityBonusProto = infinityBonusProtoRef.As<InfinityGemBonusPrototype>();
            if (!Verify.IsNotNull(infinityBonusProto)) return 0;

            return ModRankFromPoints(infinityBonusProtoRef, points, out remainder);
        }

        public CanSetInfinityRankResult CanSetInfinityRank(PrototypeId infinityBonusProtoRef, int rank, bool checkTempPoints)
        {
            if (!Verify.IsTrue(infinityBonusProtoRef != PrototypeId.Invalid)) return CanSetInfinityRankResult.ErrorGeneric;
            if (!Verify.IsTrue(rank >= 0)) return CanSetInfinityRankResult.ErrorGeneric;

            if (IsInfinitySystemUnlocked() == false)
                return CanSetInfinityRankResult.ErrorLevelRequirement;

            if (rank > 0)
            {
                if (IsInfinityGemBonusPrerequisiteRequirementMet(infinityBonusProtoRef, checkTempPoints) == false)
                    return CanSetInfinityRankResult.ErrorPrerequisiteRequirement;
            }
            else
            {
                if (GameDataTables.Instance.InfinityGetBonusPostreqsTable.CanInfinityGemBonusBeRemoved(infinityBonusProtoRef, this, checkTempPoints) == false)
                    return CanSetInfinityRankResult.ErrorCannotRemove;
            }

            return CanSetInfinityRankResult.Success;
        }

        public bool IsInfinityGemBonusPrerequisiteRequirementMet(PrototypeId infinityBonusProtoRef, bool checkTempPoints)
        {
            if (!Verify.IsTrue(infinityBonusProtoRef != PrototypeId.Invalid)) return false;

            InfinityGemBonusPrototype infinityBonusProto = infinityBonusProtoRef.As<InfinityGemBonusPrototype>();
            if (!Verify.IsNotNull(infinityBonusProto)) return false;

            if (infinityBonusProto.Prerequisites.IsNullOrEmpty())
                return true;

            foreach (PrototypeId prereqBonusProtoRef in infinityBonusProto.Prerequisites)
            {
                // Any of the prereq bonuses is enough to satisfy this
                if (GetInfinityPointsSpentOnBonus(prereqBonusProtoRef, checkTempPoints) > 0)
                    return true;
            }

            return false;
        }

        public void InfinityPointAllocationCommit(NetMessageInfinityPointAllocationCommit commitMessage)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return;

            Verify.IsTrue(InfinityPointAllocationClearTemporary() == false, $"[{this}] already had a pending allocation");

            using var setDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> setDict);

            // Set temp properties received from the client
            long pointsSpent = 0;

            for (int i = 0; i < commitMessage.AllocationsCount; i++)
            {
                NetMessageSelectInfinityGemBonus allocation = commitMessage.AllocationsList[i];

                PrototypeId infinityBonusProtoRef = (PrototypeId)allocation.GemBonusProtoRefID;

                // Get the prototype for validation
                InfinityGemBonusPrototype infinityBonusProto = infinityBonusProtoRef.As<InfinityGemBonusPrototype>();
                if (!Verify.IsNotNull(infinityBonusProto))
                    goto end;

                Properties[PropertyEnum.InfinityPointsSpentTemp, infinityBonusProtoRef] = allocation.Points;
                pointsSpent += GetInfinityPointsSpentOnBonus(infinityBonusProtoRef, true);
            }

            // Validate the spent number of points
            long totalInfinityPoints = player.GetTotalInfinityPoints();
            if (!Verify.IsTrue(pointsSpent <= totalInfinityPoints, $"Number of points spent [{pointsSpent}] exceeds the total available number [{totalInfinityPoints}] for [{this}]"))
                goto end;

            // Calculate rank for each bonus
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityPointsSpentTemp))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);

                // The number of points received from the client should not have a remainder
                int rank = GetInfinityRankForPointCost(infinityBonusProtoRef, kvp.Value, out long remainder);
                if (!Verify.IsTrue(remainder == 0))
                    goto end;

                // Validate the rank
                CanSetInfinityRankResult result = CanSetInfinityRank(infinityBonusProtoRef, rank, true);
                if (!Verify.IsTrue(result == CanSetInfinityRankResult.Success, $"Rank validation failed for infinity bonus [{infinityBonusProtoRef.GetName()} on [{this}]"))
                    goto end;

                setDict[new(PropertyEnum.InfinityGemBonusRankTemp, infinityBonusProtoRef)] = rank;
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;

            // Commit temporary allocation
            setDict.Clear();

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityPointsSpentTemp))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);

                setDict[new(PropertyEnum.InfinityPointsSpent, infinityBonusProtoRef)] = kvp.Value;
                setDict[new(PropertyEnum.InfinityGemBonusRank, infinityBonusProtoRef)] = Properties[PropertyEnum.InfinityGemBonusRankTemp, infinityBonusProtoRef];
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;

            // Clean up
            end:
            InfinityPointAllocationClearTemporary();
        }

        public void RespecInfinity(InfinityGem gemToRespec)
        {
            // InfinityGem.None indicates that all bonuses need to be respeced
            if (gemToRespec == InfinityGem.None)
            {
                Properties.RemovePropertyRange(PropertyEnum.InfinityGemBonusRank);
                Properties.RemovePropertyRange(PropertyEnum.InfinityPointsSpent);
                return;
            }

            // Find the bonuses to respec that  match the tab (gem)
            InfinityGemBonusTable bonusTable = GameDataTables.Instance.InfinityGemBonusTable;
            using var removeListHandle = ListPool<PropertyId>.Get(out List<PropertyId> removeList);

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityPointsSpent))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);
                if (!Verify.IsTrue(infinityBonusProtoRef != PrototypeId.Invalid))
                    continue;

                InfinityGem bonusGem = bonusTable.GetGemForPrototype(infinityBonusProtoRef);
                if (bonusGem == gemToRespec)
                {
                    removeList.Add(new(PropertyEnum.InfinityGemBonusRank, infinityBonusProtoRef));
                    removeList.Add(kvp.Key);
                }
            }

            foreach (PropertyId propertyId in removeList)
                Properties.RemoveProperty(propertyId);
        }

        public void ApplyInfinityBonuses()
        {
            using var bonusListHandle = ListPool<(PrototypeId, int)>.Get(out List<(PrototypeId, int)> bonusList);

            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityGemBonusRank))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);
                int rank = kvp.Value;
                bonusList.Add((infinityBonusProtoRef, rank));
            }

            foreach (var bonus in bonusList)
                ModChangeModEffects(bonus.Item1, bonus.Item2);
        }

        private bool InfinityPointAllocationClearTemporary()
        {
            Properties.RemovePropertyRange(PropertyEnum.InfinityGemBonusRankTemp);
            return Properties.RemovePropertyRange(PropertyEnum.InfinityPointsSpentTemp);
        }

        private void InitializeInfinityBonuses()
        {
            using var setDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> setDict);

            // Infinity bonus ranks are not persistent, so they need to be recalculated

            // Calculate rank for each bonus
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityPointsSpent))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);

                int rank = GetInfinityRankForPointCost(infinityBonusProtoRef, kvp.Value, out long remainder);

                // Refund the remainder
                if (remainder != 0)
                    setDict[kvp.Key] = kvp.Value - remainder;

                setDict[new(PropertyEnum.InfinityGemBonusRank, infinityBonusProtoRef)] = rank;
            }

            foreach (var kvp in setDict)
                Properties[kvp.Key] = kvp.Value;
        }
#endif

        // Shared

        public static int ModRankFromPoints(PrototypeId modProtoRef, long points, out long remainder)
        {
            remainder = 0;

            ModPrototype modProto = modProtoRef.As<ModPrototype>();
            if (!Verify.IsNotNull(modProto)) return 0;

            Curve curve = modProto.RankCostCurve.AsCurve();
            if (!Verify.IsNotNull(curve)) return 0;

            int rank = 0;
            int ranksMax = modProto.GetRanksMax();
            remainder = points;

            while (remainder > 0 && rank < ranksMax)
            {
                int nextRankCost = curve.GetIntAt(rank + 1);
                if (nextRankCost > remainder)
                    break;

                remainder -= nextRankCost;
                rank++;
            }

            return rank;
        }

        #endregion

        #region Event Handlers

        public override void OnPropertyChange(PropertyId id, PropertyValue newValue, PropertyValue oldValue, SetPropertyFlags flags)
        {
            base.OnPropertyChange(id, newValue, oldValue, flags);
            if (flags.HasFlag(SetPropertyFlags.Refresh)) return;

            int manaTypeValue;
            ManaType manaType;

            switch (id.Enum)
            {
                case PropertyEnum.AvatarPowerUltimatePoints:
                    if (IsInWorld)
                    {
                        if (!Verify.IsTrue(GetPowerProgressionInfo(UltimatePowerRef, out PowerProgressionInfo powerInfo)))
                            return;

                        UpdatePowerRank(ref powerInfo, false);
                    }
                    break;

#if GAME_VERSION_1_48
                case PropertyEnum.AvatarPowerPointsBonus:
                    UpdatePowerPointsUnspent();
                    break;
#endif

                case PropertyEnum.AvatarMappedPower:
                    Property.FromParam(id, 0, out PrototypeId originalPowerRef);
                    PowerPrototype originalPowerProto = originalPowerRef.As<PowerPrototype>();
                    if (!Verify.IsNotNull(originalPowerProto)) return;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                    if (originalPowerProto.IsTravelPower)
                    {
                        PrototypeId mappedPowerRef = GetMappedPowerFromOriginalPower(originalPowerRef);
                        SetTravelPowerOverride(mappedPowerRef);

                        _currentAbilityKeyMapping?.SetAbilityInAbilitySlot(GetTravelPowerRef(), AbilitySlot.DedicatedTravelPower);
                    }
#endif

                    break;

#if !GAME_VERSION_1_53
                case PropertyEnum.OmegaRank:
#endif
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.InfinityGemBonusRank:
#endif
                case PropertyEnum.PvPUpgrades:
                    if (IsSimulated)
                    {
                        Property.FromParam(id, 0, out PrototypeId modProtoRef);
                        if (!Verify.IsTrue(modProtoRef != PrototypeId.Invalid))
                            return;

                        ModChangeModEffects(modProtoRef, newValue);
                    }
                    break;

                case PropertyEnum.Knockback:
                case PropertyEnum.Knockdown:
                case PropertyEnum.Knockup:
                case PropertyEnum.Mesmerized:
                case PropertyEnum.Stunned:
                case PropertyEnum.StunnedByHitReact:
                    if (newValue == true)
                    {
                        // Clear pending actions / continuous powers on loss of control
                        if (IsInPendingActionState(PendingActionState.WaitingForPrevPower) || IsInPendingActionState(PendingActionState.AfterPowerMove))
                            CancelPendingAction();

                        SetContinuousPower(PrototypeId.Invalid, _continuousPowerData.TargetId, Vector3.Zero, 0, true);
                    }
                        
                    break;

                case PropertyEnum.AllianceOverride:
                case PropertyEnum.Confused:

                    var alliance = Alliance;
                    ControlledAgent?.SetSummonedAllianceOverride(alliance);
                    CurrentTeamUpAgent?.SetSummonedAllianceOverride(alliance);
                    break;

                case PropertyEnum.PetHealthPctBonus:
                case PropertyEnum.PetDamagePctBonus:

                    var controlledAgent = ControlledAgent;
                    if (controlledAgent != null)
                    {
                        controlledAgent.Properties[PropertyEnum.PetHealthPctBonus] = Properties[PropertyEnum.PetHealthPctBonus];
                        controlledAgent.Properties[PropertyEnum.PetDamagePctBonus] = Properties[PropertyEnum.PetDamagePctBonus];
                    }
                    break;

                case PropertyEnum.EnduranceAddBonus:
                case PropertyEnum.EnduranceBase:
                case PropertyEnum.EndurancePctBonus:
                    Property.FromParam(id, 0, out manaTypeValue);
                    manaType = (ManaType)manaTypeValue;

                    if (manaType == ManaType.TypeAll)
                    {
                        // Update max for all mana types
                        foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
                        {
                            ManaType protoManaType = primaryManaBehaviorProto.ManaType;
                            Properties[PropertyEnum.EnduranceMax, protoManaType] = GetEnduranceMax(protoManaType);
                        }
                    }
                    else
                    {
                        // Update max just for the mana type that was affected
                        Properties[PropertyEnum.EnduranceMax, manaType] = GetEnduranceMax(manaType);
                    }

                    break;

                case PropertyEnum.EnduranceMax:
                    Property.FromParam(id, 0, out manaTypeValue);
                    manaType = (ManaType)manaTypeValue;

                    // Rescale current endurance
                    if (IsAliveInWorld && flags.HasFlag(SetPropertyFlags.Deserialized) == false)
                    {
                        float endurance = Properties[PropertyEnum.Endurance, manaType];

                        // 0 max endurance is treated as having full endurance (this will be reset to 0 later if needed)
                        float ratio = oldValue > 0f ? Math.Min(endurance / oldValue, 1f) : 1f;
                        Properties[PropertyEnum.Endurance, manaType] = newValue * ratio;
                    }

                    // Update client value
                    Properties[PropertyEnum.EnduranceMaxOther, manaType] = newValue;
                    break;

                case PropertyEnum.SecondaryResource:
                    TryActivateOnSecondaryResourceValueChangeProcs(newValue);
                    break;

                case PropertyEnum.SecondaryResourcePips:
                    TryActivateOnSecondaryResourcePipsChangeProcs(newValue, oldValue);
                    break;

                case PropertyEnum.SecondaryResourceMax:
                    // Clamp current value to new max
                    float secondaryResourceMax = newValue;
                    if (secondaryResourceMax != 0f && secondaryResourceMax < Properties[PropertyEnum.SecondaryResource])
                        Properties[PropertyEnum.SecondaryResource] = secondaryResourceMax;
                    break;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.SecondaryResourceMaxBase:
                    Properties[PropertyEnum.SecondaryResourceMax] = (float)newValue + Properties[PropertyEnum.SecondaryResourceMaxChange];
                    break;

                case PropertyEnum.SecondaryResourceMaxChange:
                    Properties[PropertyEnum.SecondaryResourceMax] = Properties[PropertyEnum.SecondaryResourceMaxBase] + (float)newValue;
                    break;

                case PropertyEnum.SecondaryResourceMaxPipsBase:
                    Properties[PropertyEnum.SecondaryResourceMaxPips] = (int)newValue + Properties[PropertyEnum.SecondaryResourceMaxPipsChg];
                    break;

                case PropertyEnum.SecondaryResourceMaxPipsChg:
                    Properties[PropertyEnum.SecondaryResourceMaxPips] = Properties[PropertyEnum.SecondaryResourceMaxPipsBase] + (int)newValue;
                    break;
#endif

                case PropertyEnum.SecondaryResourceOverride:
                    if (oldValue != PrototypeId.Invalid)
                    {
                        // Clear old override behavior
                        SecondaryResourceManaBehaviorPrototype manaBehaviorOverrideProto = GameDatabase.GetPrototype<SecondaryResourceManaBehaviorPrototype>(oldValue);
                        if (!Verify.IsNotNull(manaBehaviorOverrideProto))
                            break;

                        UnassignManaBehaviorPowers(manaBehaviorOverrideProto);
                    }
                    else
                    {
                        // Clear default behavior (if any)
                        SecondaryResourceManaBehaviorPrototype defaultManaBehaviorProto = AvatarPrototype?.SecondaryResourceBehavior;
                        if (defaultManaBehaviorProto != null)
                            UnassignManaBehaviorPowers(defaultManaBehaviorProto);
                    }

                    // Initialize the new override
                    InitializeSecondaryManaBehaviors();
                    break;

                case PropertyEnum.StatDurability:
                case PropertyEnum.StatStrength:
                case PropertyEnum.StatFightingSkills:
                case PropertyEnum.StatSpeed:
                case PropertyEnum.StatEnergyProjection:
                case PropertyEnum.StatIntelligence:
                case PropertyEnum.StatAllModifier:
                case PropertyEnum.StatDurabilityModifier:
                case PropertyEnum.StatStrengthModifier:
                case PropertyEnum.StatFightingSkillsModifier:
                case PropertyEnum.StatSpeedModifier:
                case PropertyEnum.StatEnergyProjectionModifier:
                case PropertyEnum.StatIntelligenceModifier:
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.StatDurabilityDmgPctPerPoint:
                case PropertyEnum.StatStrengthDmgPctPerPoint:
                case PropertyEnum.StatFightingSkillsDmgPctPerPoint:
                case PropertyEnum.StatSpeedDmgPctPerPoint:
                case PropertyEnum.StatEnergyDmgPctPerPoint:
                case PropertyEnum.StatIntelligenceDmgPctPerPoint:
#endif
                    if (IsInWorld)
                        ScheduleStatsPowerRefresh();
                    break;

                case PropertyEnum.PowerChargesMax:
                {
                    Property.FromParam(id, 0, out PrototypeId powerProtoRef);
                    if (!Verify.IsTrue(powerProtoRef != PrototypeId.Invalid))
                        break;

                    int chargesAvailable = Properties[PropertyEnum.PowerChargesAvailable, powerProtoRef];
                    if (newValue.RawLong < oldValue.RawLong)
                    {
                        // Remove extra charges if the max number went down
                        if (newValue >= chargesAvailable)
                            break;

                        if (newValue > 0 && TestStatus(EntityStatus.ExitingWorld) == false)
                            Properties[PropertyEnum.PowerChargesAvailable, powerProtoRef] = newValue;

                        // Cancel generation of the next charge by resetting the cooldown
                        foreach (PropertyEnum cooldownProperty in Property.CooldownProperties)
                            Properties.RemoveProperty(new(cooldownProperty, powerProtoRef));
                    }
                    else if (chargesAvailable < newValue)
                    {
                        // Start generating charges if we can now have more of them
                        Power power = GetPower(powerProtoRef);
                        if (power != null && power.IsOnCooldown() == false)
                            power.StartCooldown();
                    }

                    break;
                }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.PowerChargesMaxBonus:
                {
                    Property.FromParam(id, 0, out PrototypeId powerProtoRef);

                    int chargesMaxOld = Properties[PropertyEnum.PowerChargesMax, powerProtoRef];
                    int chargesMaxNew = chargesMaxOld - oldValue + newValue;

                    Power power = GetPower(powerProtoRef);

                    // This indicates whether this power has charges on its own or all extra charges are coming from bonuses
                    bool hasBaselineCharges = power != null && power.Properties.HasProperty(PropertyEnum.PowerChargesMax);

                    if (chargesMaxOld == 0)
                    {
                        // Initialize charges for powers that don't have baseline charges
                        PropertyId chargesAvailableProp = new(PropertyEnum.PowerChargesAvailable, powerProtoRef);
                        if (power != null && power.IsOnCooldown() == false && Properties.HasProperty(chargesAvailableProp) == false)
                            Properties[chargesAvailableProp] = 1;

                        if (chargesMaxNew == 1 && hasBaselineCharges == false)
                            chargesMaxNew++;
                    }
                    else if (chargesMaxNew == 1 && hasBaselineCharges == false)
                    {
                        // Revert to normal behavior if this power doesn't have baseline charges
                        chargesMaxNew = 0;
                    }

                    Properties[PropertyEnum.PowerChargesMax, powerProtoRef] = chargesMaxNew;
                    break;
                }
#endif

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.PowerChargesMaxBonusForKwd:
                {
                    // These will be applied when the power is assigned if currently not in the world
                    if (IsAliveInWorld == false)
                        break;

                    Property.FromParam(id, 0, out PrototypeId keywordProtoRef);

                    // Apply bonus to power progression powers
                    using var powerInfoListHandle = ListPool<PowerProgressionInfo>.Get(out List<PowerProgressionInfo> powerInfoList);
                    GetPowerProgressionInfos(powerInfoList);

                    foreach (PowerProgressionInfo powerInfo in powerInfoList)
                    {
                        PowerPrototype powerProto = powerInfo.PowerPrototype;
                        if (!Verify.IsNotNull(powerProto))
                            continue;

                        if (HasPowerWithKeyword(powerProto, keywordProtoRef) == false)
                            continue;

                        Properties[PropertyEnum.PowerChargesMaxBonus, powerProto.DataRef] = newValue;
                    }

                    // Apply bonus to mapped powers
                    using var mappedPowerDictHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> mappedPowerDict);

                    foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
                        mappedPowerDict.Add(kvp.Key, kvp.Value);

                    foreach (var kvp in mappedPowerDict)
                    {
                        PowerPrototype mappedPowerProto = GameDatabase.GetPrototype<PowerPrototype>(kvp.Value);
                        if (!Verify.IsNotNull(mappedPowerProto))
                            continue;

                        if (HasPowerWithKeyword(mappedPowerProto, keywordProtoRef) == false)
                            continue;

                        Properties[PropertyEnum.PowerChargesMaxBonus, mappedPowerProto.DataRef] = newValue;
                    }

                    break;
                }
#endif

                case PropertyEnum.PowerCooldownDuration:
                    if (IsInWorld)
                    {
                        Property.FromParam(id, 0, out PrototypeId powerProtoRef);
                        PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
                        if (!Verify.IsNotNull(powerProto))
                            break;

                        if (Power.IsCooldownPersistent(powerProto))
                            Properties[PropertyEnum.PowerCooldownDurationPersistent, powerProtoRef] = newValue;
                    }

                    break;

                case PropertyEnum.PowerCooldownStartTime:
                    if (IsInWorld)
                    {
                        Property.FromParam(id, 0, out PrototypeId powerProtoRef);
                        PowerPrototype powerProto = powerProtoRef.As<PowerPrototype>();
                        if (!Verify.IsNotNull(powerProto))
                            break;

                        if (Power.IsCooldownPersistent(powerProto))
                            Properties[PropertyEnum.PowerCooldownStartTimePersistent, powerProtoRef] = newValue;
                    }

                    break;

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
                case PropertyEnum.DifficultyTierPreference:
                    {
                        Player player = GetOwnerOfType<Player>();
                        if (player != null)
                        {
                            player.SendDifficultyTierPreferenceToPlayerManager();
                            player.UpdatePartyDifficulty(newValue);
                        }
                    }
                    break;
#endif

#if GAME_VERSION_1_53
                case PropertyEnum.EquipmentSetLevel:
                {
                    Property.FromParam(id, 0, out PrototypeId equipmentSetRef);
                    UpdateEquipmentSet(equipmentSetRef);
                    break;
                }
#endif

#if GAME_VERSION_1_53
                case PropertyEnum.EquipmentSetLevelBonus:
                {
                    Property.FromParam(id, 0, out PrototypeId equipmentSetRef);
                    if (Properties[PropertyEnum.EquipmentSetLevel, equipmentSetRef] > 0)
                        UpdateEquipmentSet(equipmentSetRef);
                    break;
                }
#endif
            }
        }

        public override void OnAreaChanged(ref RegionLocation oldLocation, ref RegionLocation newLocation)
        {
            base.OnAreaChanged(ref oldLocation, ref newLocation);

            var oldArea = oldLocation.Area;
            var newArea = newLocation.Area;
            if (oldArea == newArea) return;

            var player = GetOwnerOfType<Player>();
            if (player == null) return;

            if (oldArea != null)
            {
                PlayerLeftAreaGameEvent evt = new(player, oldArea.PrototypeDataRef);
                oldArea.PopulationArea?.OnPlayerLeft();
                oldArea.PlayerLeftAreaEvent.Invoke(evt);
                oldArea.Region.PlayerLeftAreaEvent.Invoke(evt);
            }

            if (newArea != null)
            {
                PlayerEnteredAreaGameEvent evt = new(player, newArea.PrototypeDataRef);
                newArea.PopulationArea?.OnPlayerEntered();
                newArea.PlayerEnteredAreaEvent.Invoke(evt);
                newArea.Region.PlayerEnteredAreaEvent.Invoke(evt);
                player.OnScoringEvent(new(ScoringEventType.AreaEnter, newArea.Prototype));
            }
        }

        public override void OnCellChanged(ref RegionLocation oldLocation, ref RegionLocation newLocation, ChangePositionFlags flags)
        {
            base.OnCellChanged(ref oldLocation, ref newLocation, flags);

            Cell oldCell = oldLocation.Cell;
            Cell newCell = newLocation.Cell;
            if (oldCell == newCell) return;

            var player = GetOwnerOfType<Player>();
            if (player == null) return;

            if (oldCell != null)
            {
                PlayerLeftCellGameEvent evt = new(player, oldCell.PrototypeDataRef);
                oldCell.PlayerLeftCellEvent.Invoke(evt);
                oldCell.Region.PlayerLeftCellEvent.Invoke(evt);
            }

            if (newCell != null)
            {
                PlayerEnteredCellGameEvent evt = new(player, newCell.PrototypeDataRef);
                newCell.PlayerEnteredCellEvent.Invoke(evt);
                newCell.Region.PlayerEnteredCellEvent.Invoke(evt);
            }
        }

        public override void OnEnteredWorld(EntitySettings settings)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return;

            Region region = Region;
            if (!Verify.IsNotNull(region)) return;

            player.UpdateScoringEventContext();

            var teamUpAgent = CurrentTeamUpAgent;
            if (teamUpAgent != null)
            {
                if (teamUpAgent.IsLiveTuningEnabled)
                {
                    SetOwnerTeamUpAgent(teamUpAgent);
                    teamUpAgent.ApplyTeamUpAffixesToAvatar(this);
                }
                else
                    Properties.RemoveProperty(PropertyEnum.AvatarTeamUpAgent);
            }

            InitAbilityKeyMappings();

            base.OnEnteredWorld(settings);

            Properties[PropertyEnum.AvatarTimePlayedStart] = Game.CurrentTime;

            // Enable primary resource regen (this will be disabled by mana behavior initialization if needed)
            foreach (PrimaryResourceManaBehaviorPrototype primaryManaBehaviorProto in GetPrimaryResourceManaBehaviors())
                EnableEnduranceRegen(primaryManaBehaviorProto.ManaType);

            // Assign powers
            InitializePowers();

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            if (Game.InfinitySystemEnabled)
            {
                InitializeInfinityBonuses();
            }
            else
#endif
            {
#if !GAME_VERSION_1_53
                InitializeOmegaBonuses();
#endif
            }

            OnEnteredWorldSetTransformMode();

            // Last active time is checked in onEnteredWorldSetTransformMode() and ObjectiveTracker::doTrackerUpdate()
            Properties[PropertyEnum.AvatarLastActiveTime] = Game.CurrentTime;

            UpdateAvatarSynergyCondition();
            UpdateAvatarSynergyExperienceBonus();
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            CurrentTeamUpAgent?.SetTeamUpsAtMaxLevel(player);   // Needed to calculate team-up synergies
#endif

            ApplyLiveTuneServerConditions();

            RestoreSelfAppliedPowerConditions();     // This needs to happen after we assign powers
            UpdateBoostConditionPauseState(region.PausesBoostConditions());

            // Unlock chapters and waypoints that should be unlocked by default
            player.UnlockChapters();
            player.UnlockWaypoints();

            RegionPrototype regionProto = region.Prototype;
            if (regionProto != null)
            {
                var waypointRef = regionProto.WaypointAutoUnlock;
                if (waypointRef != PrototypeId.Invalid)
                    player.UnlockWaypoint(waypointRef);
                if (regionProto.WaypointAutoUnlockList.HasValue())
                    foreach(var waypointUnlockRef in regionProto.WaypointAutoUnlockList)
                        player.UnlockWaypoint(waypointUnlockRef);
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            UpdateTalentPowers();
#else
            UpdateSpecializationPowers();
#endif

            var missionManager = player.MissionManager;
            if (missionManager != null)
            {
                // Restore missions from Avatar
                missionManager.RestoreAvatarMissions(this);
                // Update interest
                missionManager.UpdateMissionInterest();
            }

            // summoner condition
            foreach (var summon in new SummonedEntityIterator(this))
                summon.AddSummonerCondition(Id);

            // Finish the switch (if there was one)
            player.Properties.RemovePropertyRange(PropertyEnum.AvatarSwitchPending);

            // update achievement score
            player.AchievementManager.UpdateScore();

            // Update AOI of the owner player
            AreaOfInterest aoi = player.AOI;
            aoi.Update(RegionLocation.Position, true);

            // Update party
            Party party = Party;
            if (party != null)
            {
                AssignPartyBonusPower();
                SetPartySize(party.NumMembers);
                SyncPartyBoostConditions();
            }

            // Assign region passive powers (e.g. min health tutorial power)
            AssignRegionPowers();

            // Spawn team-up / controlled entities
            RespawnPersistentAgents();

            if (regionProto != null)
            {
                if (regionProto.Chapter != PrototypeId.Invalid)
                    player.SetActiveChapter(regionProto.Chapter);

                if (regionProto.IsNPE == false)
                    player.UnlockNewPlayerUISystems();
            }

            ScheduleEntityEvent(_avatarEnteredRegionEvent, TimeSpan.Zero);

            player.TryDoVendorXPCapRollover();
        }

        private void ApplyLiveTuneServerConditions()
        {
            foreach (var conditionRef in GameDatabase.GlobalsPrototype.LiveTuneServerConditions)
            {
                var conditionProto = GameDatabase.GetPrototype<ConditionPrototype>(conditionRef);

                if (LiveTuningManager.GetLiveConditionTuningVar(conditionProto, ConditionTuningVar.eCTV_Enabled) != 1.0f)
                {
                    if (ConditionCollection.GetConditionByRef(conditionRef) != null) continue;
                    var condition = ConditionCollection.AllocateCondition();
                    condition.InitializeFromConditionPrototype(ConditionCollection.NextConditionId, Game, Id, Id, Id, conditionProto, TimeSpan.Zero);
                    ConditionCollection.AddCondition(condition);
                }
                else
                {
                    ConditionCollection.RemoveConditionsWithConditionPrototypeRef(conditionRef);
                }
            }
        }

        private void RemoveLiveTuneServerConditions()
        {
            foreach (var conditionRef in GameDatabase.GlobalsPrototype.LiveTuneServerConditions)
                ConditionCollection.RemoveConditionsWithConditionPrototypeRef(conditionRef);
        }

        public override void OnExitedWorld()
        {
            base.OnExitedWorld();

            // Clear dialog target
            Player player = GetOwnerOfType<Player>();
            player?.SetDialogTargetId(InvalidId, InvalidId);

            // despawn teamups / controlled entities
            DespawnPersistentAgents();

            if (PartyId != 0)
            {
                UnassignPartyBonusPower();
                SetPartySize(1);
            }

            CancelEnduranceEvents();

            // Pause boosts while not in the world
            UpdateBoostConditionPauseState(true);

            // Remove the avatar synergy condition
            if (_avatarSynergyConditionId != ConditionCollection.InvalidConditionId)
            {
                ConditionCollection.RemoveCondition(_avatarSynergyConditionId);
                _avatarSynergyConditionId = ConditionCollection.InvalidConditionId;
            }

            RemoveLiveTuneServerConditions();

            UpdateTimePlayed(player);

            Properties.RemoveProperty(PropertyEnum.NumMissionAllies);
            Properties.RemovePropertyRange(PropertyEnum.PowersRespecResult);

            // Store missions to Avatar
            player?.MissionManager?.StoreAvatarMissions(this);

            // Cancel events
            EventScheduler scheduler = Game.GameEventScheduler;
            scheduler.CancelEvent(_refreshStatsPowerEvent);
            scheduler.CancelEvent(_transformModeExitPowerEvent);
            scheduler.CancelEvent(_transformModeChangeEvent);
            scheduler.CancelEvent(_deathDialogEvent);

            // Remove summoner conditions
            foreach (var summon in new SummonedEntityIterator(this))
                summon.RemoveSummonerCondition(Id);
        }

        /* TODO: flying handling to mirror the client.
        public override void OnLocomotionStateChanged(ref LocomotionState oldState, ref LocomotionState newState)
        {
            base.OnLocomotionStateChanged(ref oldState, ref newState);
        }
        */

        #endregion

        #region Time

        public TimeSpan GetTimePlayed()
        {
            TimeSpan savedTimePlayed = Properties[PropertyEnum.AvatarTotalTimePlayed];

            TimeSpan currentTimePlayed = TimeSpan.Zero;
            TimeSpan startTime = Properties[PropertyEnum.AvatarTimePlayedStart];
            if (startTime != TimeSpan.Zero)
                currentTimePlayed = Game.CurrentTime - startTime;

            return savedTimePlayed + currentTimePlayed;
        }

        private void UpdateTimePlayed(Player player)
        {
            player?.UpdateTimePlayed();

            Properties[PropertyEnum.AvatarTotalTimePlayed] = GetTimePlayed();
            Properties[PropertyEnum.AvatarTimePlayedStart] = TimeSpan.Zero;

            // AvatarLastActiveCalendarTime is used by the client to choose the voice line to play when the client logs in
            Properties[PropertyEnum.AvatarLastActiveTime] = Game.CurrentTime;
            Properties[PropertyEnum.AvatarLastActiveCalendarTime] = (long)Clock.UnixTime.TotalMilliseconds;
        }

        #endregion

        #region Party

        // PartyBoost is a power assigned to players in party. This is used in 1.10 and maybe other versions too.

        public void AssignPartyBonusPower()
        {
            if (IsInWorld == false)
                return;

            PrototypeId partyBonusPower = AvatarPrototype.PartyBonusPower;
            if (partyBonusPower == PrototypeId.Invalid)
                return;

            if (GetPower(partyBonusPower) != null)
                return;

            PowerIndexProperties indexProps = new(0, CharacterLevel, CombatLevel);
            AssignPower(partyBonusPower, indexProps);
        }

        public void UnassignPartyBonusPower()
        {
            if (IsInWorld == false)
                return;

            PrototypeId partyBonusPower = AvatarPrototype.PartyBonusPower;
            if (partyBonusPower == PrototypeId.Invalid)
                return;

            UnassignPower(partyBonusPower);
        }

        public void SetPartySize(int partySize)
        {
            Properties[PropertyEnum.PartySize] = partySize;

            // Potentially move this to OnPropertyChange?
            foreach (Condition condition in ConditionCollection)
            {
                if (condition.Properties.HasProperty(PropertyEnum.PartySize))
                    condition.Properties[PropertyEnum.PartySize] = partySize;
            }

            // This eval doesn't seem to be used in any data for version 1.52, but it may have been used in older versions.
            EvalPrototype evalOnPartySizeChange = AvatarPrototype.OnPartySizeChange;
            Verify.IsTrue(evalOnPartySizeChange == null, LoggingLevel.Debug);
        }

        // PartyBoostCondition is a condition that scales with the number of party members that have this condition (e.g. Avengers Assemble boosts).

        public void OnPartyBoostConditionAdded(Condition condition)
        {
            if (condition.IsPartyBoost() == false)
                return;

            Player player = GetOwnerOfType<Player>();
            if (player != null && player.IsSwitchingAvatar)
                return;

            if (player != null && player.PartyId != 0)
            {
                SyncPartyBoostConditions();
            }
            else
            {
                condition.Properties[PropertyEnum.PartyBoostCount] = 1;
                condition.RunEvalPartyBoost();
            }
        }

        public void OnPartyBoostConditionRemoved(Condition condition)
        {
            if (condition.IsPartyBoost() == false)
                return;

            Player player = GetOwnerOfType<Player>();
            if (player != null && player.IsSwitchingAvatar)
                return;

            if (player != null && player.PartyId != 0)
                SyncPartyBoostConditions();
        }

        public void ResetPartyBoostConditions()
        {
            foreach (Condition condition in ConditionCollection)
            {
                if (condition.IsPartyBoost() == false)
                    continue;

                if (condition.Properties[PropertyEnum.PartyBoostCount] <= 1)
                    continue;

                condition.Properties[PropertyEnum.PartyBoostCount] = 1;
                condition.RunEvalPartyBoost();
            }
        }

        public bool SyncPartyBoostConditions()
        {
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return false;

            List<ulong> boosts = null;  // allocate on demand

            foreach (Condition condition in ConditionCollection)
            {
                if (condition.IsPartyBoost() == false)
                    continue;

                if (!Verify.IsTrue(condition.ConditionPrototypeRef != PrototypeId.Invalid))
                    continue;

                boosts ??= new();
                PrototypeGuid conditionGuid = GameDatabase.GetPrototypeGuid(condition.ConditionPrototypeRef);
                boosts.Add((ulong)conditionGuid);
            }

            // Even if there are no party boosts currently, notify anyway to clear the conditions that may have previously been applied.
            ServiceMessage.PartyBoostUpdate message = new(player.DatabaseUniqueId, boosts);
            ServerManager.Instance.SendMessageToService(GameServiceType.PlayerManager, message);
#endif
            // V48_FIXME
            return true;
        }

        #endregion

        #region Guild

        public bool SetGuildMembership(ulong guildId, string guildName, GuildMembership guildMembership)
        {
            if (_guildId == guildId && _guildName == guildName && _guildMembership == guildMembership)
                return false;

            _guildId = guildId;
            _guildName = guildName;
            _guildMembership = guildMembership;

            GuildMember.SendEntityGuildInfo(this, guildId, guildName, guildMembership);

            return true;
        }

        #endregion

        protected override void BuildString(StringBuilder sb)
        {
            base.BuildString(sb);

            sb.AppendLine($"{nameof(_playerName)}: {_playerName}");
            sb.AppendLine($"{nameof(_ownerPlayerDbId)}: 0x{OwnerPlayerDbId:X}");

            if (_guildId != GuildManager.InvalidGuildId)
            {
                sb.AppendLine($"{nameof(_guildId)}: {_guildId}");
                sb.AppendLine($"{nameof(_guildName)}: {_guildName}");
                sb.AppendLine($"{nameof(_guildMembership)}: {_guildMembership}");
            }

            for (int i = 0; i < _abilityKeyMappings.Count; i++)
                sb.AppendLine($"{nameof(_abilityKeyMappings)}[{i}]: {_abilityKeyMappings[i]}");
        }

        #region Scheduled Events

        private void AvatarEnteredRegion()
        {
            var player = GetOwnerOfType<Player>();
            if (player == null) return;

            var region = Region;
            region?.AvatarEnteredRegionEvent.Invoke(new(player, region.PrototypeDataRef));
            player.OnScoringEvent(new(ScoringEventType.RegionEnter));
        }

        public void ScheduleSwapInPower()
        {
            ScheduleEntityEventCustom(_activateSwapInPowerEvent, TimeSpan.FromMilliseconds(700));
            _activateSwapInPowerEvent.Get().Initialize(this);
        }

        private void ScheduleRecheckContinuousPower(TimeSpan delay)
        {
            if (_recheckContinuousPowerEvent.IsValid)
            {
                Game.GameEventScheduler.RescheduleEvent(_recheckContinuousPowerEvent, delay);
                return;
            }

            ScheduleEntityEvent(_recheckContinuousPowerEvent, delay);
        }

        private class AvatarEnteredRegionEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).AvatarEnteredRegion();
        }

        private class RefreshStatsPowersEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).RefreshStatsPower();
        }

        private class RecheckContinuousPowerEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).CheckContinuousPower();
        }

        private class DismissTeamUpAgentEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DismissTeamUpAgent(true);
        }

        private class DespawnControlledEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DespawnControlledAgent();
        }

        private class DelayedPowerActivationEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DelayedPowerActivation();
        }

        private class ActivateSwapInPowerEvent : TargetedScheduledEvent<Entity>
        {
            public void Initialize(Avatar avatar)
            {
                _eventTarget = avatar;
            }

            public override void OnTriggered()
            {
                Avatar avatar = (Avatar)_eventTarget;
                PrototypeId swapInPowerRef = GameDatabase.GlobalsPrototype.AvatarSwapInPower;

                PowerActivationSettings settings = new(avatar.Id, avatar.RegionLocation.Position, avatar.RegionLocation.Position);
                settings.Flags = PowerActivationSettingsFlags.NotifyOwner;

                avatar.ActivatePower(swapInPowerRef, ref settings);
            }
        }

        private class EnableEnduranceRegenEvent : CallMethodEventParam1<Entity, ManaType>
        {
            protected override CallbackDelegate GetCallback() => (t, p1) => ((Avatar)t).EnableEnduranceRegen(p1);
        }

        private class UpdateEnduranceEvent : CallMethodEventParam1<Entity, ManaType>
        {
            protected override CallbackDelegate GetCallback() => (t, p1) => ((Avatar)t).UpdateEndurance(p1);
        }

        private class TransformModeChangeEvent : CallMethodEventParam2<Entity, PrototypeId, PrototypeId>
        {
            protected override CallbackDelegate GetCallback() => (t, p1, p2) => ((Avatar)t).DoTransformModeChangeCallback(p1, p2);
        }

        private class TransformModeExitPowerEvent : CallMethodEventParam1<Entity, PrototypeId>
        {
            protected override CallbackDelegate GetCallback() => (t, p1) => ((Avatar)t).DoTransformModeExitPowerCallback(p1);
        }

        private class UnassignMappedPowersForRespecEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).UnassignMappedPowersForRespec();
        }

        private class BodyslideTeleportToTownEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DoBodyslideTeleportToTown();
        }

        private class BodyslideTeleportFromTownEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DoBodyslideTeleportFromTown();
        }

        private class PowerTeleportEvent : CallMethodEventParam1<Entity, PrototypeId>
        {
            protected override CallbackDelegate GetCallback() => (t, p1) => ((Avatar)t).DoPowerTeleport(p1);
        }

        private class DeathDialogEvent : CallMethodEvent<Entity>
        {
            protected override CallbackDelegate GetCallback() => (t) => ((Avatar)t).DeathDialogCallback();
        }

        #endregion
    }
}
