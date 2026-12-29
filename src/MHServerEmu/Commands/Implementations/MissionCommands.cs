using MHServerEmu.Commands.Attributes;
using MHServerEmu.Core.Network;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.Missions;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Regions;
using static MHServerEmu.Commands.Implementations.DebugCommands;

namespace MHServerEmu.Commands.Implementations
{
    [CommandGroup("mission")]
    [CommandGroupDescription("Commands related to the mission system.")]
    public class MissionCommands : CommandGroup
    {
        [Command("debug")]
        [CommandUsage("mission debug [on|off]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string Debug(string[] @params, NetClient client)
        {
            if ((@params.Length > 0 && Enum.TryParse(@params[0], true, out Switch flags)) == false)
                flags = Switch.Off;   // Default Off

            MissionManager.Debug = (flags == Switch.On) ? true : false;

            return $"Mission Log [{flags}]";
        }

        [Command("resetstory")]
        [CommandDescription("Reset all main story missions.")]
        [CommandUsage("mission resetstory")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string ResetStory(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;

            var avatar = playerConnection.Player.CurrentAvatar;
            if (avatar == null) return "Current Avatar not found.";

            avatar.ResetMissions();

            return "Story missions reset";
        }

        [Command("completestory")]
        [CommandDescription("Set all main story missions to completed.")]
        [CommandUsage("mission completestory")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string CompleteStory(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;

            var manager = playerConnection.Player?.MissionManager;
            if (manager == null) return "Mission manager is null.";

            foreach (PrototypeId missionRef in Enum.GetValues(typeof(StoryMissionsPrototypeId)))
            {
                var mission = manager.MissionByDataRef(missionRef);
                if (mission != null && mission.State != MissionState.Completed)
                    mission.SetState(MissionState.Completed, true);
            }

            return "Story missions set to completed";
        }

        [Command("region")]
        [CommandDescription("List all the mission prototypes in the current region.")]
        [CommandUsage("mission region")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string Region(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            if (playerConnection == null) return "PlayerConnection not found";

            Region region = playerConnection.Player.GetRegion();
            if (region == null) return "No region found.";

            CommandHelper.SendMessage(client, $"Missions in {region.PrototypeName} :", true);
            CommandHelper.SendMessageSplit(client, string.Join("\r\n", region.MissionManager.ActiveMissions.Select(GameDatabase.GetFormattedPrototypeName)), false);
            return string.Empty;
        }

        [Command("info")]
        [CommandDescription("Display information about the given mission.")]
        [CommandUsage("mission info [pattern]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Info(string[] @params, NetClient client)
        {
            string errorMessage = GetMissionFromPattern(client, @params[0], out List<Mission> missionsFound);
            if (errorMessage != null) return errorMessage;

            if (missionsFound.Count == 1)
            {
                var text = missionsFound[0].ToString();
                CommandHelper.SendMessage(client, $"Mission info:", true);
                CommandHelper.SendMessageSplit(client, string.Join("\r\n", text), false);
                return string.Empty;
            }

            CommandHelper.SendMessage(client, $"Multiple matches found :", true);
            CommandHelper.SendMessageSplit(client, string.Join("\r\n", missionsFound.Select(k => k.PrototypeName)), false);

            return string.Empty;
        }

        [Command("complete")]
        [CommandDescription("Complete the given mission.")]
        [CommandUsage("mission complete [pattern]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Complete(string[] @params, NetClient client)
        {
            string errorMessage = GetMissionFromPattern(client, @params[0], out List<Mission> missionsFound);
            if (errorMessage != null) return errorMessage;

            if (missionsFound.Count == 1)
            {
                var mission = missionsFound[0];
                if (mission != null && mission.State != MissionState.Completed)
                {
                    mission.SetState(MissionState.Completed, true);
                    return $"{mission.PrototypeName} completed";
                }
                else
                {
                    return $"{mission.PrototypeName} already completed";
                }
            }

            CommandHelper.SendMessage(client, $"Multiple matches found :", true);
            CommandHelper.SendMessageSplit(client, string.Join("\r\n", missionsFound.Select(k => k.PrototypeName)), false);

            return string.Empty;
        }

        [Command("reset")]
        [CommandDescription("Restart the given mission.")]
        [CommandUsage("mission reset [pattern]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Reset(string[] @params, NetClient client)
        {
            string errorMessage = GetMissionFromPattern(client, @params[0], out List<Mission> missionsFound);
            if (errorMessage != null) return errorMessage;

            if (missionsFound.Count == 1)
            {
                missionsFound[0].RestartMission();
                return $"{missionsFound[0].PrototypeName} restarted";
            }

            CommandHelper.SendMessage(client, $"Multiple matches found :", true);
            CommandHelper.SendMessageSplit(client, string.Join("\r\n", missionsFound.Select(k => k.PrototypeName)), false);

            return string.Empty;
        }

        private string GetMissionFromPattern(NetClient client, string pattern, out List<Mission> missionsFound)
        {
            missionsFound = new();

            PlayerConnection playerConnection = (PlayerConnection)client;
            Game game = playerConnection?.Game;
            if (game == null) return "Game not found";

            missionsFound.AddRange(playerConnection.Player?.MissionManager?.FindMissionsByPattern(pattern));

            Region region = playerConnection.Player.GetRegion();
            if (region != null)
                missionsFound.AddRange(region.MissionManager?.FindMissionsByPattern(pattern));

            if (missionsFound.Count == 0) return $"No mission found";

            return null;
        }

        public enum StoryMissionsPrototypeId : ulong
        {
            // Act0/CH00Raft
            CH00RaftTutorial = 3988755028944361303,

#if GAME_VERSION_1_52
            // Act0/CH00TrainingRoom
            CH00NPEEternitySplinter = 15270503549571702218,
            CH00NPETrainingRoom = 17508547083537161214,
#endif

            // Story/CH01HellsKitchen
            CH01Main1CleaningUpTheKitchen = 12039607666173157509,
            CH01Main2VenomsVengeance = 2180395688807505533,
            CH01Main3ShockerUnchained = 12387850922441449176,
            CH01Main4VillainousPursuit = 11885196984710995869,
            CH01Main5TabletOfLifeAndTime = 2018163037961003023,

#if GAME_VERSION_1_48
            // Act1/Ch02BrooklynDocks
            CH02Main1PursuingtheHood = 4483291783235968592, // SortOrder: 10
            CH02Side1ExperimentQ36 = 15926809835359968515, // SortOrder: 20
            CH02MinorStorageYard1 = 17388238655816015117, // SortOrder: 21
            CH02MinorStorageYard2 = 7542694774540344590, // SortOrder: 22
            CH02MinorStorageYard3 = 12187821614493539599, // SortOrder: 23
            CH02Side4DiscoverICPatrol = 7634629801272024744, // SortOrder: 50
            CH02Side2MysteriousOldVideo = 7460715727486984099, // SortOrder: 30
            CH02Side3TheTaskmastersLesson = 8621430073338699889, // SortOrder: 31
            CH02MinorConstructionSite1 = 18332068497782349640, // SortOrder: 32
            CH02MinorConstructionSite2 = 7461040899015647049, // SortOrder: 33
            CH02MinorCargoFreighter1 = 15599773155212271156, // SortOrder: 40

            // Act1/Ch03Madripoor
            CH03Main1TheEyesofSHIELD = 4240260219150605432, // SortOrder: 10
            CH03Side1TheLostPatrol = 1417792218806098888, // SortOrder: 20
            CH03MinorBuccaneerBeach1 = 12144677267189537870, // SortOrder: 21
            CH03MinorBuccaneerBeach2 = 3560352379220204623, // SortOrder: 22
            CH03MinorBuccaneerBeach3 = 17358621600071425104, // SortOrder: 23
            CH03Side2SnakesintheGrass = 3740458015030320369, // SortOrder: 30
            CH03MinorBambooForest1 = 15607819086224759734, // SortOrder: 31
            CH03MinorBambooForest2 = 4717655587088243639, // SortOrder: 32
            CH03MinorBambooForest3 = 9292796312910240696, // SortOrder: 33
            CH03Side3RepelBroodScouts = 7451498836134665476, // SortOrder: 40
            CH03MinorHiddenCove1 = 16108698098326706892, // SortOrder: 41
            CH03MinorHiddenCove2 = 5075540921564601037, // SortOrder: 42
            CH03Side4TheMuramasaBlade = 12401744155657444550, // SortOrder: 50
            CH03MinorLowtown1 = 7886659850895497677, // SortOrder: 51
            CH03MinorLowtown2 = 17622987043162364366, // SortOrder: 52
            CH03MinorLowtown3 = 3827974575754058191, // SortOrder: 53
            CH03Main2TheTabletChase = 17354161632492395509, // SortOrder: 60

            // Act1/Ch04HellsKitchen2
            CH04Main1CorruptioninBlue = 16077794021884567148, // SortOrder: 10
            CH04Main2TheKingpinFalls = 12089832800120085980, // SortOrder: 11
            CH04Main3TroubleatXaviers = 3755555273684229742, // SortOrder: 12
            CH04Side1PoisonontheStreets = 18175464429795352408, // SortOrder: 20
            CH04MinorLowerEastSide1 = 4099647264850386323, // SortOrder: 30
            CH04MinorLowerEastSide2 = 11603165408266952084, // SortOrder: 31
            CH04MinorLowerEastSide3 = 6955922558187543957, // SortOrder: 32
            CH04MinorLowerEastSide4 = 5310715058914860438, // SortOrder: 33
            CH04MinorUpperEastSide1 = 435892964248788374, // SortOrder: 34
            CH04MinorUpperEastSide2 = 11524425944633646487, // SortOrder: 35
            CH04MinorUpperEastSide3 = 6800474566330817944, // SortOrder: 36

            // Act2/Ch05MutantTown
            CH05Main1PurificationCrusade = 6004575036869844672, // SortOrder: 10
            CH05Side1TheMeanestStreets = 9943488271709838852, // SortOrder: 20
            CH05MinorWretchedSlum1 = 2483162486498925667, // SortOrder: 30
            CH05MinorWretchedSlum2 = 13517432377619717220, // SortOrder: 31
            CH05MinorRuinedProjects1 = 16992275970079989053, // SortOrder: 40
            CH05MinorRuinedProjects2 = 8228875822318034238, // SortOrder: 41
            CH05MinorMorlockUnderground1 = 5974481253437415152, // SortOrder: 50
            CH05MinorMorlockUnderground2 = 14631061638949183217, // SortOrder: 51
            CH05MinorMorlockUnderground3 = 758054764468772594, // SortOrder: 52

            // Act2/Ch06FortStryker
            CH06Main1StrykerUnderSiege = 4766989216640671355, // SortOrder: 10
            CH06Side1DangerousTech = 13941045178512383144, // SortOrder: 20
            CH06MinorHuntingGrounds1 = 752239871155838395, // SortOrder: 21
            CH06MinorHuntingGrounds2 = 10633588249079848380, // SortOrder: 22
            CH06Side2CleansingWrath = 805563749217475863, // SortOrder: 30
            CH06Side3DataLoss = 7019731994593860249, // SortOrder: 31
            CH06MinorTrainingCamp1 = 10326540666680057017, // SortOrder: 32
            CH06MinorTrainingCamp2 = 1634059027499588794, // SortOrder: 33
            CH06MinorOuterCompound1 = 8876141597323173200, // SortOrder: 40
            CH06MinorOuterCompound2 = 16342443471162776913, // SortOrder: 41
            CH06MinorOuterCompound3 = 2540832834476186962, // SortOrder: 42

            // Act2/Ch07SavageLand
            CH07Main1ASinisterPlan = 7003974976724540418, // SortOrder: 10
            CH07Side2TheGreatBugHunt = 17431867706478632151, // SortOrder: 15
            CH07Side1LittleLostJungleLord = 11851996225592434443, // SortOrder: 20
            CH07MinorDinosaurJungle1 = 17659528890558323951, // SortOrder: 21
            CH07MinorDinosaurJungle2 = 7850154543789972720, // SortOrder: 22
            CH07MinorDinosaurJungle3 = 12501858662300523761, // SortOrder: 23
            CH07Side3InfestationMostVile = 15910717053939621534, // SortOrder: 30
            CH07Side4PrisonersOfTheBrood = 10908896693351489177, // SortOrder: 31
            CH07MinorInfestedJungle1 = 15658257001717898460, // SortOrder: 32
            CH07Side5MutateGenesis = 16636697378750471175, // SortOrder: 40
            CH07MinorMutateMarsh1 = 8952993764758002608, // SortOrder: 41
            CH07Main2AVisitWithSHIELD = 11351005442554666315, // SortOrder: 50

            // Act2/Ch08Latveria
            CH08Main1StarktechOnTheLoose = 4006800835115949522, // SortOrder: 10
            CH08Main2DefeatTheIntelligencia = 12604202336571629260, // SortOrder: 11
            CH08Main3SmashHYDRA = 16330154269100874239, // SortOrder: 12
            CH08Main4ADoomedWorld = 16162233718856555213, // SortOrder: 13
            CH08Main5VictoryLap = 7156358880856644122, // SortOrder: 14
            CH08Side1HulkbusterArmory = 8678464592909049004, // SortOrder: 20
            CH08Side2PoisonedBrew = 4745820353844222683, // SortOrder: 21
            CH08Side3DoomsLethalLegion = 2501316682617396453, // SortOrder: 22

            // Act3/Ch09Asgard
            NorwayRemotePathToAsgard = 11063493963688124109, // SortOrder: 1
            CH09Main1AFrostyReception = 309281272960588727, // SortOrder: 10
            CH09Main2BattleForAsgard = 16108375005434616604, // SortOrder: 11
            CH09Main3CityUnderSiege = 17548083398808574668, // SortOrder: 12
            CH09Main4ThroneOfDeceit = 8548340817161165500, // SortOrder: 13
            CH09Main5ClaimYourReward = 15564694830852873028, // SortOrder: 14
            CH09Side1MysteriousReadings = 12699638787573095575, // SortOrder: 20
#else
            CH02M1PursuingtheHood = 9023005140006673904,
            CH02M2AIMLab = 6152302201091463663,
            CH02M3CleaningtheYard = 6864579066306502076,
            CH02M4AnImportantTask = 17450495646416838123,
            CH02M5SomethingFishy = 11958716054822329725,
            CH02M6BargeIn = 16551603174138714725,

            CH03M1MeetInMadripoor = 2411365884406996002,
            CH03M2TheLostPatrol = 16450625401512008553,
            CH03M3SnakesintheGrass = 2379423066362748050,
            CH03M4EyesofSHIELD = 14553657398579174106,
            CH03M5TheMuramasaBlade = 13760316042511653991,
            CH03M6TheTabletChase = 3645611232768629657,

            CH04M1CorruptionInBlue = 488113815984479278,
            CH04M2PoisonInTheStreets = 7132716867153894677,
            CH04M3ClutchesOfTheKingPin = 689101055940042173,
            CH04M4ToppleTheKingpin = 4577923555173997602,
            CH04M5TroubleatXaviers = 5881376551054089266,

            CH05M1PurificationCrusade = 13548972618267237983,
            CH05M2MorlockUnderground = 11480444822467255824,
            CH05M3ChurchOfPurification = 18246490693870165708,

            CH06M1DangerousTechInFortStryker = 7510168730973381101,
            CH06M2CleansingWrath = 7381688785141701814,
            CH06M3StrykerUnderSiege = 12384591629388815900,

            CH07M1JetToTheJungle = 5782860060075695120,
            CH07M2InfestationMostVile = 13095692361079332412,
            CH07M3MutateGenesis = 6064609115356273572,
            CH07M4ASinisterPlan = 15811526009050176420,
            CH07M5AVisitWithSHIELD = 12833355164438633709,

            CH08M1StarktechAndTheIntelligencia = 4572735373997777149,
            CH08M2SmashHYDRA = 7765219607455406493,
            CH08M3ADoomedWorld = 6934907781807217259,
            CH08M4VictoryLap = 16876035236001814968,
            CH08Side3DoomsLethalLegion = 17642491112597102012,

            CH09M1AFrostyReception = 7881545985209211733,
            CH09M2BattleForAsgard = 17539112805425617594,
            CH09M3CityUnderSiege = 13914513569467865706,
            CH09M4ThroneOfDeceit = 4917040259561101914,
#endif

            // Act3/Ch10SecretInvasion
            CH10Main1TheresNoPlaceLikeHome = 15892710982401794316, // SortOrder: 10
            CH10Main2MysteriesInMadripoor = 12674455325186466011, // SortOrder: 20
            CH10Main3TowerOfIntrigue = 9031201734025551552, // SortOrder: 30
            CH10Main4AGatherIntelligence = 15243774829094576163, // SortOrder: 40
            CH10Main4BSkrullsAtSchool = 1418466953644678947, // SortOrder: 50
            CH10Main4CSkrullsInStarkTower = 9232874567518200052, // SortOrder: 60
            CH10Main4DSkrullsOnTheStreets = 14077014987781382384, // SortOrder: 70
            CH10Main5CulminationOfWar = 14703490378628669207, // SortOrder: 80
            CH10Main6HeroesTriumph = 61027896657714661, // SortOrder: 90
        }
    }
}
