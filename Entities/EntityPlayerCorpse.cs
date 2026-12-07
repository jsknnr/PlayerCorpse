using PlayerCorpse.Systems;
using PlayerCorpse.UI;
using System;
using System.IO;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace PlayerCorpse.Entities
{
    public class EntityPlayerCorpse : EntityAgent
    {
        private const int ForceCollectionTimePacketId = 141325;

        private ILogger? _modLogger;
        private long _lastInteractMs;
        private HudCircleRenderer? _interactRing;
        private CorpseRegistry? _registry;
        private float _chunkCheckAccum;

        private float SecondsPassed { get; set; }

        private long LastInteractPassedMs
        {
            get { return World.ElapsedMilliseconds - _lastInteractMs; }
            set { _lastInteractMs = value; }
        }

        public ILogger ModLogger => _modLogger ?? Api.Logger;
        public InventoryGeneric? Inventory { get; set; }

        public double CreationTime
        {
            get { return WatchedAttributes.GetDouble("creationTime", Api.World.Calendar.TotalHours); }
            set { WatchedAttributes.SetDouble("creationTime", value); }
        }

        public string CreationRealDatetime
        {
            get { return WatchedAttributes.GetString("creationRealDatetime", "no data"); }
            set { WatchedAttributes.SetString("creationRealDatetime", value); }
        }

        public string OwnerUID
        {
            get { return WatchedAttributes.GetString("ownerUID"); }
            set { WatchedAttributes.SetString("ownerUID", value); }
        }

        public string OwnerName
        {
            get { return WatchedAttributes.GetString("ownerName"); }
            set { WatchedAttributes.SetString("ownerName", value); }
        }

        public bool IsFree
        {
            get
            {
                double hoursPassed = Api.World.Calendar.TotalHours - CreationTime;
                int hoursForFree = Core.FreeCorpseAfterTime(Api);

                bool alwaysFree = hoursForFree == 0;
                bool neverFree = hoursForFree < 0;
                bool freeNow = hoursPassed > hoursForFree;

                return alwaysFree || !neverFree && freeNow;
            }
        }

        public Guid CorpseId { get; set; } = Guid.NewGuid();

        // New behavior introduced in VS 1.22 seems to make it impossible to retrieve submerged corpses
        // Anything with a MaterialDensity < 1000 should float, making it possible to retrieve the corpse.
        // 900 is just a shot in the dark, it may need tweaked later.
        public override float MaterialDensity => 900f;

        public override void Initialize(EntityProperties properties, ICoreAPI api, long InChunkIndex3d)
        {
            base.Initialize(properties, api, InChunkIndex3d);

            _modLogger = api.ModLoader.GetModSystem<Core>().Mod.Logger;

            if (api is ICoreClientAPI capi)
            {
                _interactRing = capi.ModLoader.GetModSystem<CorpseInteractHud>()?.Renderer;
            }
            else
            {
                _registry = api.ModLoader.GetModSystem<CorpseRegistry>();
            }
        }

        public override void OnEntitySpawn()
        {
            base.OnEntitySpawn();
            _registry?.Register(this);
        }

        public override void OnEntityLoaded()
        {
            base.OnEntityLoaded();
            if (Inventory != null)
            {
                Inventory.Api = Api;
                Inventory.ResolveBlocksOrItems();
            }
            _registry?.Register(this);
        }

        public override bool ShouldReceiveDamage(DamageSource damageSource, float damage)
        {
            if (Core.Config.CanFired == false && damageSource.Type == EnumDamageType.Fire)
            {
                return false;
            }

            if (Core.Config.HasHealth == false)
            {
                return false;
            }

            return base.ShouldReceiveDamage(damageSource, damage);
        }

        public override void OnGameTick(float dt)
        {
            base.OnGameTick(dt);

            _chunkCheckAccum += dt;
            if (_chunkCheckAccum > 1f)
            {
                _chunkCheckAccum = 0f;
                EnsureListedInChunk();
            }

            float collectionTime = Core.CorpseCollectionTime(Api);

            if (LastInteractPassedMs > 300)
            {
                if (SecondsPassed != 0 && _interactRing != null)
                {
                    _interactRing.CircleVisible = false;
                }
                SecondsPassed = 0;
            }
            else
            {
                SecondsPassed += dt;
                if (Api.Side == EnumAppSide.Client)
                {
                    if (_interactRing != null)
                    {
                        _interactRing.CircleProgress = SecondsPassed / collectionTime;
                    }
                    if (SecondsPassed > collectionTime)
                    {
                        ForceUpdateSecondsPassedOnServer();
                    }
                }
            }

            if (Api is ICoreClientAPI capi)
            {
                if (OwnerUID == capi.World.Player.PlayerUID && Api.World.Rand.NextDouble() < 0.3)
                {
                    capi.World.SpawnParticles(new SimpleParticleProperties()
                    {
                        MinPos = Pos.XYZ,
                        Color = GetRandomColor(Api.World.Rand),
                        MinSize = 0.2f,
                        MaxSize = 0.3f,
                        MinVelocity = new Vec3f(-0.1f, 0.5f, -0.1f),
                        AddVelocity = new Vec3f(0.2f, 1.5f, 0.2f),
                        MinQuantity = 1,
                        LifeLength = 1,
                        WithTerrainCollision = false,
                        LightEmission = ColorUtil.WhiteArgb
                    });
                }
            }
        }

        /// <summary>
        /// Selection raycasts and interaction lookups only see entities listed in a loaded chunk. The game lists an
        /// entity in its chunk only when it is first received and silently skips that when the chunk is not present
        /// yet, and a later re-send never lists it. Such a corpse is drawn but can never be clicked until a relog.
        /// This puts the corpse back into its chunk's list whenever it is missing, on either side.
        /// </summary>
        private void EnsureListedInChunk()
        {
            IWorldChunk? chunk = Api.World.BlockAccessor.GetChunkAtBlockPos(Pos.AsBlockPos);
            if (chunk == null)
            {
                return;
            }

            // Empty client chunks allocate their entity array on the first AddEntity call.
            Entity[] entities = chunk.Entities ?? Array.Empty<Entity>();
            int count = chunk.EntitiesCount;
            for (int i = 0; i < entities.Length; i++)
            {
                Entity entity = entities[i];
                if (entity == null)
                {
                    if (i >= count) break;
                    continue;
                }
                if (entity == this)
                {
                    return;
                }
            }

            IBlockAccessor accessor = Api.World.BlockAccessor;
            long chunkIndex = MapUtil.Index3dL(
                (int)Pos.X / GlobalConstants.ChunkSize,
                (int)Pos.InternalY / GlobalConstants.ChunkSize,
                (int)Pos.Z / GlobalConstants.ChunkSize,
                accessor.MapSizeX / GlobalConstants.ChunkSize,
                accessor.MapSizeZ / GlobalConstants.ChunkSize);

            chunk.AddEntity(this);
            InChunkIndex3d = chunkIndex;
            ModLogger.Notification("{0} (id {1}) was missing from its chunk's entity list on the {2} side, re-listed it",
                GetName(), EntityId, Api.Side);
        }

        private void ForceUpdateSecondsPassedOnServer()
        {
            if (Api is ICoreClientAPI capi)
            {
                capi.Network.SendEntityPacket(EntityId, ForceCollectionTimePacketId, [(byte)SecondsPassed]);
            }
        }

        public override void OnReceivedClientPacket(IServerPlayer player, int packetid, byte[] data)
        {
            base.OnReceivedClientPacket(player, packetid, data);

            if (packetid == ForceCollectionTimePacketId)
            {
                if (data?.Length > 0 && data[0] > SecondsPassed)
                {
                    SecondsPassed = data[0];
                }
            }
        }

        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode)
        {
            if (byEntity is EntityPlayer entityPlayer)
            {
                IPlayer byPlayer = World.PlayerByUid(entityPlayer.PlayerUID);
                if (byPlayer != null)
                {
                    if (!CanCollect(byPlayer))
                    {
                        if (byPlayer is IServerPlayer sp)
                        {
                            sp.SendIngameError("", Lang.Get("game:ingameerror-not-corpse-owner"));
                        }
                    }
                    else
                    {
                        if (Api.Side == EnumAppSide.Server)
                        {
                            if (Inventory == null || Inventory.Count == 0)
                            {
                                string msg = string.Format(
                                    "{0} at {1} is empty and will be removed immediately, id {2}",
                                    GetName(), ModUtil.RelativeToSpawn(Pos.XYZ, Api), EntityId);
                                ModLogger.Notification(msg);
                                Die();
                            }
                            else if (SecondsPassed > Core.CorpseCollectionTime(Api))
                            {
                                Collect(byPlayer);
                            }
                        }

                        LastInteractPassedMs = World.ElapsedMilliseconds;
                        return;
                    }
                }
            }

            base.OnInteract(byEntity, itemslot, hitPosition, mode);
        }

        private bool CanCollect(IPlayer byPlayer)
        {
            if (byPlayer.Entity.Alive)
            {
                if (byPlayer.PlayerUID == OwnerUID ||
                    byPlayer.WorldData.CurrentGameMode == EnumGameMode.Creative ||
                    IsFree)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Moves the contents into the player's inventory (overflow drops at their feet) and removes the corpse.
        /// Server side only. Also used when the owner is revived at the death location.
        /// </summary>
        public void Collect(IPlayer byPlayer)
        {
            if (Inventory != null)
            {
                Vec3d dropPos = byPlayer.Entity.Pos.XYZ.AddCopy(0, 1, 0);
                foreach (var slot in Inventory)
                {
                    if (slot.Empty)
                    {
                        continue;
                    }

                    // TryGiveItemstack reports success even when only part of the stack fit,
                    // so always check what is left over and drop that on the ground.
                    ItemStack stack = slot.Itemstack;
                    byPlayer.InventoryManager.TryGiveItemstack(stack);
                    if (stack.StackSize > 0)
                    {
                        Api.World.SpawnItemEntity(stack, dropPos);
                    }
                    slot.Itemstack = null;
                    slot.MarkDirty();
                }
            }

            string msg = string.Format(
                "{0} at {1} can be collected by {2}, id {3}",
                GetName(),
                ModUtil.RelativeToSpawn(Pos.XYZ, Api),
                byPlayer.PlayerName,
                EntityId);

            ModUtil.LogCorpseEvent(Api, ModLogger, msg);

            Die();
        }

        public override void Die(EnumDespawnReason reason = EnumDespawnReason.Death, DamageSource? damageSourceForDeath = null)
        {
            if (reason == EnumDespawnReason.Death && Inventory != null)
            {
                Inventory.Api = Api; // fix strange null
                Inventory.DropAll(Pos.XYZ.AddCopy(0, 1, 0));
            }

            string msg = string.Format(
                "{0} at {1} was destroyed, id {2}",
                GetName(),
                ModUtil.RelativeToSpawn(Pos.XYZ, Api),
                EntityId);

            ModUtil.LogCorpseEvent(Api, ModLogger, msg);

            base.Die(reason, damageSourceForDeath);
            _registry?.Unregister(EntityId);
        }

        public override void OnEntityDespawn(EntityDespawnData despawn)
        {
            base.OnEntityDespawn(despawn);

            if (_interactRing != null && SecondsPassed != 0)
            {
                _interactRing.CircleVisible = false;
            }

            // Unload, out of range and disconnect keep the corpse in the world; everything else removes it.
            if (_registry != null && despawn?.Reason is EnumDespawnReason.Death or EnumDespawnReason.Removed
                or EnumDespawnReason.Expire or EnumDespawnReason.Combusted or EnumDespawnReason.PickedUp)
            {
                _registry.Unregister(EntityId);
            }
        }

        public override void ToBytes(BinaryWriter writer, bool forClient)
        {
            if (Inventory != null && Inventory.Count > 0 && WatchedAttributes != null)
            {
                WatchedAttributes.SetString("invid", Inventory.InventoryID);
                Inventory.ToTreeAttributes(WatchedAttributes);
            }

            base.ToBytes(writer, forClient);
        }

        public override void FromBytes(BinaryReader reader, bool forClient)
        {
            base.FromBytes(reader, forClient);

            if (WatchedAttributes != null)
            {
                string inventoryID = WatchedAttributes.GetString("invid");
                int qslots = WatchedAttributes.GetInt("qslots", 0);

                Inventory = new InventoryGeneric(qslots, inventoryID, Api);
                Inventory.FromTreeAttributes(WatchedAttributes);

                if (Api != null)
                {
                    Inventory.ResolveBlocksOrItems();
                }
            }
        }

        public override string GetName()
        {
            return Lang.Get("{0}'s corpse", OwnerName);
        }

        public override string GetInfoText()
        {
            var sb = new StringBuilder();

            sb.Append(base.GetInfoText());
            sb.AppendLine(Lang.Get($"{Constants.ModId}:corpse-created(date={{0}})", CreationRealDatetime));

            if (IsFree)
            {
                sb.AppendLine(Lang.Get($"{Constants.ModId}:corpse-free"));
            }

            return sb.ToString();
        }

        public override WorldInteraction[] GetInteractionHelp(IClientWorldAccessor world, EntitySelection es, IClientPlayer player)
        {
            return [new WorldInteraction
            {
                ActionLangCode = $"{Constants.ModId}:blockhelp-collect",
                MouseButton = EnumMouseButton.Right
            }];
        }

        private static int GetRandomColor(Random rand)
        {
            int a = 255;
            int r = rand.Next(200, 256);
            int g = rand.Next(100, 156);
            int b = rand.Next(0, 56);

            return ColorUtil.ToRgba(a, r, g, b);
        }
    }
}
