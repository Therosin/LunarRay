using LunarRay.Core.World;

namespace LunarRay.Core;

/// <summary>
/// Godot-like gameplay scene tree scaffold used by Program startup.
/// </summary>
public sealed class GameSceneTree
{
    public required RootNode Root { get; init; }
    public required WorldManagerNode WorldManager { get; init; }
    public required QuestManagerNode QuestManager { get; init; }
    public required InventoryManagerNode InventoryManager { get; init; }
    public required PlayerInventoriesNode PlayerInventories { get; init; }
    public PlayerInventoryNode? Player01Inventory { get; init; }
    public required WorldNode World { get; init; }
    public required RendererNode Renderer { get; init; }
    public required TerrainNode Terrain { get; init; }
    public required PlacesNode Places { get; init; }
    public required ObjectsNode Objects { get; init; }
    public required PlayerManagerNode PlayerManager { get; init; }
    public required PlayersNode Players { get; init; }
    public PlayerNode? Player01 { get; init; }
    public CameraNode? Camera { get; init; }
    public required NPCManagerNode NPCManager { get; init; }
    public required NPCsNode NPCs { get; init; }
    public NPCNode? NPC01 { get; init; }

    public static GameSceneTree Create(IWorldRuntime worldRuntime, GameScenePreset preset = GameScenePreset.SinglePlayerDefault)
    {
        return preset switch
        {
            GameScenePreset.SinglePlayerDefault => CreateSinglePlayerDefault(worldRuntime),
            GameScenePreset.HeadlessServer => CreateHeadlessServer(worldRuntime),
            _ => CreateSinglePlayerDefault(worldRuntime),
        };
    }

    public static T RequireNode<T>(Node root, string path) where T : Node
    {
        if (root is null) throw new ArgumentNullException(nameof(root));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", nameof(path));

        var node = root.GetNode(path);
        if (node is not T typed)
            throw new InvalidOperationException($"Required node '{path}' ({typeof(T).Name}) was not found.");

        return typed;
    }

    private static GameSceneTree CreateSinglePlayerDefault(IWorldRuntime worldRuntime)
    {
        if (worldRuntime is null) throw new ArgumentNullException(nameof(worldRuntime));

        var root = new RootNode();

        var worldManager = Add(root, new WorldManagerNode());
        var questManager = Add(root, new QuestManagerNode());

        var inventoryManager = Add(root, new InventoryManagerNode());
        var playerInventories = Add(inventoryManager, new PlayerInventoriesNode());
        var player01Inventory = Add(playerInventories, new PlayerInventoryNode("Player01"));

        var world = Add(root, new WorldNode());
        var renderer = Add(world, new RendererNode());
        var terrain = Add(world, new TerrainNode());
        var places = Add(world, new PlacesNode());
        var objects = Add(world, new ObjectsNode());

        if (string.IsNullOrWhiteSpace(worldRuntime.RootNode.Name))
            worldRuntime.RootNode.Name = "WorldRuntime";
        terrain.AddChild(worldRuntime.RootNode);

        var playerManager = Add(root, new PlayerManagerNode());
        var players = Add(playerManager, new PlayersNode());
        var player01 = Add(players, new PlayerNode("Player01"));
        var camera = Add(player01, new CameraNode());

        var npcManager = Add(root, new NPCManagerNode());
        var npcs = Add(npcManager, new NPCsNode());
        var npc01 = Add(npcs, new NPCNode("NPC01"));

        playerManager.BindPlayersRoot(players);
        worldManager.BindRuntime(worldRuntime);
        worldManager.BindPlayerManager(playerManager);

        return new GameSceneTree
        {
            Root = root,
            WorldManager = worldManager,
            QuestManager = questManager,
            InventoryManager = inventoryManager,
            PlayerInventories = playerInventories,
            Player01Inventory = player01Inventory,
            World = world,
            Renderer = renderer,
            Terrain = terrain,
            Places = places,
            Objects = objects,
            PlayerManager = playerManager,
            Players = players,
            Player01 = player01,
            Camera = camera,
            NPCManager = npcManager,
            NPCs = npcs,
            NPC01 = npc01,
        };
    }

    private static GameSceneTree CreateHeadlessServer(IWorldRuntime worldRuntime)
    {
        if (worldRuntime is null) throw new ArgumentNullException(nameof(worldRuntime));

        var root = new RootNode();

        var worldManager = Add(root, new WorldManagerNode());
        var questManager = Add(root, new QuestManagerNode());

        var inventoryManager = Add(root, new InventoryManagerNode());
        var playerInventories = Add(inventoryManager, new PlayerInventoriesNode());

        var world = Add(root, new WorldNode());
        var renderer = Add(world, new RendererNode());
        renderer.Hide();
        var terrain = Add(world, new TerrainNode());
        var places = Add(world, new PlacesNode());
        var objects = Add(world, new ObjectsNode());

        if (string.IsNullOrWhiteSpace(worldRuntime.RootNode.Name))
            worldRuntime.RootNode.Name = "WorldRuntime";
        terrain.AddChild(worldRuntime.RootNode);

        var playerManager = Add(root, new PlayerManagerNode());
        var players = Add(playerManager, new PlayersNode());
        playerManager.ActivePlayerId = string.Empty;
        playerManager.BindPlayersRoot(players);

        var npcManager = Add(root, new NPCManagerNode());
        var npcs = Add(npcManager, new NPCsNode());

        worldManager.BindRuntime(worldRuntime);
        worldManager.BindPlayerManager(playerManager);
        worldManager.UsePlayerCameraFocus = false;

        return new GameSceneTree
        {
            Root = root,
            WorldManager = worldManager,
            QuestManager = questManager,
            InventoryManager = inventoryManager,
            PlayerInventories = playerInventories,
            Player01Inventory = null,
            World = world,
            Renderer = renderer,
            Terrain = terrain,
            Places = places,
            Objects = objects,
            PlayerManager = playerManager,
            Players = players,
            Player01 = null,
            Camera = null,
            NPCManager = npcManager,
            NPCs = npcs,
            NPC01 = null,
        };
    }

    private static T Add<T>(Node parent, T child) where T : Node
    {
        parent.AddChild(child);
        return child;
    }
}
