package dev.nitro.livenbt.roots;

import dev.nitro.livenbt.protocol.ErrorCode;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.ListTag;
import net.minecraft.nbt.Tag;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.util.ProblemReporter;
import net.minecraft.world.level.storage.TagValueInput;
import net.minecraft.world.level.storage.TagValueOutput;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

/**
 * Live player inventory as a virtual 41-slot compound. Edits replace one slot in
 * the Inventory list (NBT slot-number space) and reload the entity.
 */
public final class InventoryRoot implements RootAdapter {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");
    private final MinecraftServer server;
    private final String playerName;

    public InventoryRoot(MinecraftServer server, String playerName) {
        this.server = server;
        this.playerName = playerName;
    }

    private ServerPlayer player() throws RootException {
        ServerPlayer p = server.getPlayerList().getPlayerByName(playerName);
        if (p == null) throw new RootException(ErrorCode.PLAYER_OFFLINE, RootRef.offlineMessage(playerName));
        return p;
    }

    private CompoundTag fullSnapshot(ServerPlayer p) {
        TagValueOutput out = TagValueOutput.createWithContext(ProblemReporter.DISCARDING, server.registryAccess());
        p.saveWithoutId(out);
        return out.buildResult();
    }

    private static ListTag inventoryOf(CompoundTag full) {
        return full.get("Inventory") instanceof ListTag l ? l : new ListTag();
    }

    /** Armor and offhand (26.x saves them in "equipment", not in the Inventory list); empty when none is worn. */
    private static CompoundTag equipmentOf(CompoundTag full) {
        return full.get("equipment") instanceof CompoundTag c ? c : new CompoundTag();
    }

    @Override
    public CompoundTag snapshot() throws RootException {
        CompoundTag full = fullSnapshot(player());
        return InventorySlots.toVirtual(inventoryOf(full), equipmentOf(full));
    }

    @Override
    public void set(String path, Tag value) throws RootException {
        int slot = parseSlot(path);
        if (!(value instanceof CompoundTag item))
            throw new RootException(ErrorCode.BAD_VALUE, "An inventory slot needs an item compound such as"
                    + " {id, count, components}, or {} to empty it (" + path + ").");
        applyInventory(slot, item);
    }

    @Override
    public void delete(String path) throws RootException {
        applyInventory(parseSlot(path), new CompoundTag());   // empty compound = clear
    }

    @Override
    public void add(String path, Tag value) throws RootException {
        throw new RootException(ErrorCode.UNSUPPORTED, "Inventory roots do not support add. Use set on a slot, for example slot.0.");
    }

    private void applyInventory(int slot, CompoundTag item) throws RootException {
        ServerPlayer p = player();
        CompoundTag before = fullSnapshot(p);
        CompoundTag edited = before.copy();
        if (InventorySlots.equipmentKey(slot) != null)   // armor and offhand: the game reads them from "equipment"
            edited.put("equipment", InventorySlots.withEquipment(equipmentOf(edited), slot, item));
        else
            edited.put("Inventory", InventorySlots.withSlot(inventoryOf(edited), slot, item));
        try {
            p.load(TagValueInput.create(ProblemReporter.DISCARDING, server.registryAccess(), edited));
            // the loader skips an item it cannot decode (unknown id, bad count or components) without
            // throwing, which would empty the slot and still answer ok: check that the item landed
            if (!item.keySet().isEmpty()) {
                CompoundTag full = fullSnapshot(p);
                CompoundTag now = InventorySlots.toVirtual(inventoryOf(full), equipmentOf(full))
                        .getCompound(Integer.toString(slot)).orElseGet(CompoundTag::new);
                if (!InventorySlots.landed(item, now))
                    throw new IllegalArgumentException("the game could not read item " + item.getString("id").orElse("(no id)")
                            + (now.isEmpty() ? " and left the slot empty" : ""));
            }
        } catch (Exception e) {
            try {
                p.load(TagValueInput.create(ProblemReporter.DISCARDING, server.registryAccess(), before));
            } catch (Exception restoreFailure) {
                e.addSuppressed(restoreFailure);
                LOG.error("LiveNBT: an inventory edit for {} failed and putting it back also failed; the inventory"
                        + " may be wrong until they rejoin", playerName, e);
                throw new RootException(ErrorCode.INTERNAL, "The inventory edit failed and putting " + playerName
                        + "'s inventory back also failed. Ask them to rejoin the game to reload it. Details: " + e, e);
            }
            LOG.warn("LiveNBT: Minecraft refused an inventory edit for {}; nothing was changed", playerName, e);
            throw new RootException(ErrorCode.BAD_VALUE, "Minecraft refused that item, so nothing was changed."
                    + " Check the item id, the count and the components. Details: " + e, e);
        }
    }

    private static final String SLOT_HELP = "Inventory paths are slot.<n>: 0 to 8 hotbar, 9 to 35 main,"
            + " 36 to 39 armor (feet, legs, chest, head), 40 offhand.";

    private static int parseSlot(String path) throws RootException {
        if (!path.startsWith("slot.")) throw new RootException(ErrorCode.NO_SUCH_PATH, SLOT_HELP + " Got: " + path);
        int slot;
        try {
            slot = Integer.parseInt(path.substring("slot.".length()));
        } catch (NumberFormatException e) {
            throw new RootException(ErrorCode.NO_SUCH_PATH, SLOT_HELP + " Got: " + path);
        }
        for (int s : InventorySlots.SLOTS) if (s == slot) return slot;
        throw new RootException(ErrorCode.NO_SUCH_PATH, "There is no inventory slot " + slot + ". " + SLOT_HELP);
    }
}
