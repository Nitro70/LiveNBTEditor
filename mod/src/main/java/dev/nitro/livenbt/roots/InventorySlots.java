package dev.nitro.livenbt.roots;

import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.ListTag;
import net.minecraft.nbt.Tag;

/**
 * Pure slot surgery in NBT save-format space. No game access.
 *
 * <p>The 41 virtual slots: 0-8 hotbar, 9-35 main, 36-39 armor (feet, legs, chest, head), 40 offhand.
 * Since 1.21.5 the player save keeps only slots 0-35 in the {@code Inventory} list; armor and the
 * offhand live in the {@code equipment} compound under {@code feet}, {@code legs}, {@code chest},
 * {@code head} and {@code offhand}, and the game ignores list entries past slot 35 when it loads.
 */
public final class InventorySlots {
    private InventorySlots() {}

    /** The 41 player slot numbers: 0-8 hotbar, 9-35 main, 36-39 armor, 40 offhand. */
    public static final int[] SLOTS;
    static {
        int[] s = new int[41];
        for (int n = 0; n <= 40; n++) s[n] = n;   // 0-35 hotbar+main, 36-39 armor, 40 offhand
        SLOTS = s;
    }

    /** Equipment keys for slots 36 to 40, in slot order. */
    private static final String[] EQUIPMENT_KEYS = {"feet", "legs", "chest", "head", "offhand"};

    /** The {@code equipment} key for an armor or offhand slot (36 to 40), or null for slots 0 to 35. */
    public static String equipmentKey(int slot) {
        return slot >= 36 && slot <= 40 ? EQUIPMENT_KEYS[slot - 36] : null;
    }

    /**
     * Each slot number to its item compound (Slot key stripped), or an empty compound if vacant.
     * Older save layout: every slot, armor included, comes from the list.
     */
    public static CompoundTag toVirtual(ListTag inventory) {
        return toVirtual(inventory, null);
    }

    /**
     * Each slot number to its item compound, reading 0-35 from the {@code Inventory} list and 36-40
     * from the {@code equipment} compound. With a null {@code equipment} the list supplies every slot.
     */
    public static CompoundTag toVirtual(ListTag inventory, CompoundTag equipment) {
        CompoundTag out = new CompoundTag();
        for (int slot : SLOTS) out.put(Integer.toString(slot), new CompoundTag());
        int lastFromList = equipment == null ? 40 : 35;
        for (Tag t : inventory) {
            if (!(t instanceof CompoundTag entry)) continue;
            int slot = slotOf(entry);
            if (slot < 0 || slot > lastFromList) continue;     // ignore slots outside the ones we expose
            String key = Integer.toString(slot);
            if (out.getCompound(key).map(c -> !c.isEmpty()).orElse(false)) continue; // keep first on duplicate
            CompoundTag copy = entry.copy();
            copy.remove("Slot");
            out.put(key, copy);
        }
        if (equipment != null) {
            for (int slot = 36; slot <= 40; slot++) {
                if (equipment.get(equipmentKey(slot)) instanceof CompoundTag item && !item.isEmpty())
                    out.put(Integer.toString(slot), item.copy());
            }
        }
        return out;
    }

    /**
     * A copy of {@code inventory} with {@code slot} set to {@code item} (cleared if item is empty).
     * {@code slot} must be one of {@link #SLOTS}.
     */
    public static ListTag withSlot(ListTag inventory, int slot, CompoundTag item) {
        boolean known = false;
        for (int s : SLOTS) if (s == slot) { known = true; break; }
        if (!known) throw new IllegalArgumentException("not an inventory slot: " + slot);
        ListTag out = new ListTag();
        for (Tag t : inventory) {
            if (t instanceof CompoundTag e && slotOf(e) == slot) continue;   // drop the old occupant
            out.add(t.copy());
        }
        if (!item.keySet().isEmpty()) {
            CompoundTag entry = item.copy();
            entry.putByte("Slot", (byte) slot);
            out.add(entry);
        }
        return out;
    }

    /**
     * A copy of the {@code equipment} compound (null means none yet) with armor or offhand slot
     * {@code slot} (36 to 40) set to {@code item}, or removed when the item is empty.
     */
    public static CompoundTag withEquipment(CompoundTag equipment, int slot, CompoundTag item) {
        String key = equipmentKey(slot);
        if (key == null) throw new IllegalArgumentException("not an armor or offhand slot: " + slot);
        CompoundTag out = equipment == null ? new CompoundTag() : equipment.copy();
        if (item.keySet().isEmpty()) out.remove(key);
        else {
            CompoundTag copy = item.copy();
            copy.remove("Slot");
            out.put(key, copy);
        }
        return out;
    }

    /**
     * Whether an item written to a slot arrived: the slot now holds an item with the same id
     * (namespace optional, so "diamond" matches "minecraft:diamond"). The game silently skips items
     * it cannot decode, which leaves the slot empty or unchanged.
     */
    public static boolean landed(CompoundTag requested, CompoundTag now) {
        String want = requested.getString("id").orElse("");
        String got = now.getString("id").orElse("");
        return !got.isEmpty() && withNamespace(want).equals(withNamespace(got));
    }

    private static String withNamespace(String id) {
        return id.indexOf(':') >= 0 ? id : "minecraft:" + id;
    }

    private static int slotOf(CompoundTag entry) {
        Tag s = entry.get("Slot");
        return s == null ? Integer.MIN_VALUE : s.asByte().map(Byte::intValue).orElse(Integer.MIN_VALUE);
    }
}
