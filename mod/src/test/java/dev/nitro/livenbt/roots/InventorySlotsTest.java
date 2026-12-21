package dev.nitro.livenbt.roots;

import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.ListTag;
import org.junit.jupiter.api.Test;
import static org.junit.jupiter.api.Assertions.*;

class InventorySlotsTest {

    private static CompoundTag item(int slot, String id, int count) {
        CompoundTag c = new CompoundTag();
        c.putByte("Slot", (byte) slot);
        c.putString("id", id);
        c.putInt("count", count);
        return c;
    }

    @Test void hasAll41SlotNumbers() {
        assertEquals(41, InventorySlots.SLOTS.length);
        assertEquals(0, InventorySlots.SLOTS[0]);
        assertEquals(35, InventorySlots.SLOTS[35]);
        assertEquals(36, InventorySlots.SLOTS[36]);
        assertEquals(39, InventorySlots.SLOTS[39]);
        assertEquals(40, InventorySlots.SLOTS[40]);
    }

    @Test void toVirtualIncludesEverySlotWithEmptiesAsEmptyCompound() {
        ListTag inv = new ListTag();
        inv.add(item(0, "minecraft:diamond_sword", 1));
        CompoundTag v = InventorySlots.toVirtual(inv);

        assertEquals(41, v.keySet().size());
        CompoundTag s0 = v.getCompound("0").orElseThrow();
        assertEquals("minecraft:diamond_sword", s0.getString("id").orElseThrow());
        assertFalse(s0.contains("Slot"));
        assertTrue(v.getCompound("5").orElseThrow().isEmpty());
        assertTrue(v.getCompound("40").orElseThrow().isEmpty());
    }

    @Test void withSlotReplacesAnExistingSlot() {
        ListTag inv = new ListTag();
        inv.add(item(0, "minecraft:stone", 1));
        CompoundTag newItem = new CompoundTag();
        newItem.putString("id", "minecraft:dirt");
        newItem.putInt("count", 64);

        ListTag out = InventorySlots.withSlot(inv, 0, newItem);
        assertEquals(1, out.size());
        CompoundTag e = out.getCompound(0).orElseThrow();
        assertEquals("minecraft:dirt", e.getString("id").orElseThrow());
        assertEquals(0, e.getByte("Slot").orElseThrow().byteValue());
    }

    @Test void withSlotEmptyCompoundClearsTheSlot() {
        ListTag inv = new ListTag();
        inv.add(item(0, "minecraft:stone", 1));
        inv.add(item(1, "minecraft:dirt", 1));
        ListTag out = InventorySlots.withSlot(inv, 0, new CompoundTag());
        assertEquals(1, out.size());
        assertEquals(1, out.getCompound(0).orElseThrow().getByte("Slot").orElseThrow().byteValue());
    }

    @Test void withSlotAddsANewSlot() {
        ListTag out = InventorySlots.withSlot(new ListTag(), 8, item(8, "minecraft:torch", 5));
        assertEquals(1, out.size());
        assertEquals(8, out.getCompound(0).orElseThrow().getByte("Slot").orElseThrow().byteValue());
    }

    @Test void toVirtualKeepsFirstOnDuplicate() {
        ListTag inv = new ListTag();
        inv.add(item(0, "minecraft:stone", 1));
        inv.add(item(0, "minecraft:dirt", 1));   // duplicate slot
        CompoundTag v = InventorySlots.toVirtual(inv);
        assertEquals("minecraft:stone", v.getCompound("0").orElseThrow().getString("id").orElseThrow());
    }

    private static CompoundTag bare(String id) {
        CompoundTag c = new CompoundTag();
        c.putString("id", id);
        c.putInt("count", 1);
        return c;
    }

    // Found against a real 26.4.1 server: armor and the offhand are saved in "equipment" (feet, legs,
    // chest, head, offhand), and Inventory.load ignores list entries past slot 35, so the old mapping
    // showed slots 36 to 40 as always empty and silently dropped edits to them.
    @Test void armorAndOffhandAreReadFromEquipment() {
        ListTag inv = new ListTag();
        inv.add(item(0, "minecraft:stone", 1));
        inv.add(item(39, "minecraft:dirt", 1));            // a stray list entry past 35 is not armor
        CompoundTag equipment = new CompoundTag();
        equipment.put("head", bare("minecraft:diamond_helmet"));
        equipment.put("feet", bare("minecraft:iron_boots"));
        equipment.put("offhand", bare("minecraft:shield"));
        equipment.put("body", bare("minecraft:saddle"));   // not a player slot: ignored

        CompoundTag v = InventorySlots.toVirtual(inv, equipment);
        assertEquals(41, v.keySet().size());
        assertEquals("minecraft:stone", v.getCompound("0").orElseThrow().getString("id").orElseThrow());
        assertEquals("minecraft:iron_boots", v.getCompound("36").orElseThrow().getString("id").orElseThrow());
        assertTrue(v.getCompound("37").orElseThrow().isEmpty());
        assertTrue(v.getCompound("38").orElseThrow().isEmpty());
        assertEquals("minecraft:diamond_helmet", v.getCompound("39").orElseThrow().getString("id").orElseThrow());
        assertEquals("minecraft:shield", v.getCompound("40").orElseThrow().getString("id").orElseThrow());
    }

    @Test void equipmentKeysFollowSlotOrder() {
        assertNull(InventorySlots.equipmentKey(35));
        assertEquals("feet", InventorySlots.equipmentKey(36));
        assertEquals("legs", InventorySlots.equipmentKey(37));
        assertEquals("chest", InventorySlots.equipmentKey(38));
        assertEquals("head", InventorySlots.equipmentKey(39));
        assertEquals("offhand", InventorySlots.equipmentKey(40));
        assertNull(InventorySlots.equipmentKey(41));
    }

    @Test void withEquipmentSetsAndClearsOneKey() {
        CompoundTag eq = new CompoundTag();
        eq.put("feet", bare("minecraft:iron_boots"));
        CompoundTag helmet = item(39, "minecraft:diamond_helmet", 1);   // a Slot key is dropped

        CompoundTag out = InventorySlots.withEquipment(eq, 39, helmet);
        assertEquals("minecraft:diamond_helmet", out.getCompound("head").orElseThrow().getString("id").orElseThrow());
        assertFalse(out.getCompound("head").orElseThrow().contains("Slot"));
        assertTrue(out.contains("feet"));
        assertFalse(eq.contains("head"));                      // the input is not changed

        CompoundTag cleared = InventorySlots.withEquipment(out, 36, new CompoundTag());
        assertFalse(cleared.contains("feet"));
        assertTrue(cleared.contains("head"));
        assertTrue(InventorySlots.withEquipment(null, 40, bare("minecraft:shield")).contains("offhand"));
        assertThrows(IllegalArgumentException.class, () -> InventorySlots.withEquipment(eq, 5, helmet));
    }

    // Found against a real 26.4.1 server: an unknown item id was skipped by the loader, the slot was
    // emptied, and the agent still replied ok. The root now checks that the item landed.
    @Test void landedComparesIdsWithOptionalNamespace() {
        assertTrue(InventorySlots.landed(bare("minecraft:diamond"), bare("minecraft:diamond")));
        assertTrue(InventorySlots.landed(bare("diamond"), bare("minecraft:diamond")));
        assertFalse(InventorySlots.landed(bare("minecraft:not_a_real_item"), new CompoundTag()));
        assertFalse(InventorySlots.landed(bare("minecraft:diamond"), bare("minecraft:stone")));
    }
}
