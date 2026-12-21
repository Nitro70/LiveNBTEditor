package dev.nitro.livenbt.path;

import dev.nitro.livenbt.protocol.ErrorCode;
import net.minecraft.nbt.*;
import org.junit.jupiter.api.Test;

import static org.junit.jupiter.api.Assertions.*;

/** A6: elements of byte, int and long arrays work as paths (get, set, delete, add). */
class NbtPathArrayTest {

    private static CompoundTag sample() {
        CompoundTag root = new CompoundTag();
        root.putIntArray("UUID", new int[]{11, 22, 33, 44});
        root.putByteArray("bytes", new byte[]{1, 2});
        root.putLongArray("longs", new long[]{5L, Long.MAX_VALUE});
        CompoundTag death = new CompoundTag();
        death.putIntArray("pos", new int[]{10, 64, -3});
        root.put("LastDeathLocation", death);
        return root;
    }

    @Test void getsArrayElements() throws Exception {
        CompoundTag r = sample();
        assertEquals(IntTag.valueOf(33), NbtPath.get(r, "UUID[2]"));
        assertEquals(ByteTag.valueOf((byte) 2), NbtPath.get(r, "bytes[1]"));
        assertEquals(LongTag.valueOf(Long.MAX_VALUE), NbtPath.get(r, "longs[1]"));
        assertEquals(IntTag.valueOf(64), NbtPath.get(r, "LastDeathLocation.pos[1]"));
        assertNull(NbtPath.get(r, "UUID[4]"));   // past the end reads as missing, like lists
    }

    @Test void setsArrayElementsInPlaceAndKeepsTheArrayType() throws Exception {
        CompoundTag r = sample();
        NbtPath.set(r, "UUID[0]", IntTag.valueOf(99));
        NbtPath.set(r, "LastDeathLocation.pos[1]", IntTag.valueOf(70));
        NbtPath.set(r, "bytes[0]", IntTag.valueOf(-5));          // an int node that fits a byte is fine
        NbtPath.set(r, "longs[0]", IntTag.valueOf(7));           // widened to long
        assertArrayEquals(new int[]{99, 22, 33, 44}, ((IntArrayTag) r.get("UUID")).getAsIntArray());
        assertArrayEquals(new int[]{10, 70, -3}, ((IntArrayTag) NbtPath.get(r, "LastDeathLocation.pos")).getAsIntArray());
        assertArrayEquals(new byte[]{-5, 2}, ((ByteArrayTag) r.get("bytes")).getAsByteArray());
        assertArrayEquals(new long[]{7L, Long.MAX_VALUE}, ((LongArrayTag) r.get("longs")).getAsLongArray());
        assertInstanceOf(IntArrayTag.class, r.get("UUID"));
    }

    @Test void setAtSizeAppends() throws Exception {
        CompoundTag r = sample();
        NbtPath.set(r, "UUID[4]", IntTag.valueOf(55));
        assertArrayEquals(new int[]{11, 22, 33, 44, 55}, ((IntArrayTag) r.get("UUID")).getAsIntArray());
        var e = assertThrows(NbtPath.PathException.class, () -> NbtPath.set(r, "UUID[9]", IntTag.valueOf(1)));
        assertEquals(ErrorCode.NO_SUCH_PATH, e.code());
        assertTrue(e.getMessage().contains("[0] to [4]"), e.getMessage());
    }

    @Test void deletesArrayElements() throws Exception {
        CompoundTag r = sample();
        NbtPath.delete(r, "UUID[1]");
        assertArrayEquals(new int[]{11, 33, 44}, ((IntArrayTag) r.get("UUID")).getAsIntArray());
        NbtPath.delete(r, "bytes[0]");
        assertArrayEquals(new byte[]{2}, ((ByteArrayTag) r.get("bytes")).getAsByteArray());
        NbtPath.delete(r, "longs[1]");
        assertArrayEquals(new long[]{5L}, ((LongArrayTag) r.get("longs")).getAsLongArray());
        var e = assertThrows(NbtPath.PathException.class, () -> NbtPath.delete(r, "UUID[3]"));
        assertEquals(ErrorCode.NO_SUCH_PATH, e.code());
    }

    @Test void addAppendsToAnArray() throws Exception {
        CompoundTag r = sample();
        NbtPath.add(r, "bytes", ByteTag.valueOf((byte) 9));
        assertArrayEquals(new byte[]{1, 2, 9}, ((ByteArrayTag) r.get("bytes")).getAsByteArray());
    }

    @Test void refusesValuesThatDoNotFitTheElementType() {
        CompoundTag r = sample();
        var tooBig = assertThrows(NbtPath.PathException.class, () -> NbtPath.set(r, "bytes[0]", IntTag.valueOf(300)));
        assertEquals(ErrorCode.BAD_VALUE, tooBig.code());
        assertTrue(tooBig.getMessage().contains("byte array") && tooBig.getMessage().contains("-128 to 127"), tooBig.getMessage());
        var longInInt = assertThrows(NbtPath.PathException.class,
                () -> NbtPath.set(r, "UUID[0]", LongTag.valueOf(1L << 40)));
        assertEquals(ErrorCode.BAD_VALUE, longInInt.code());
        var fractional = assertThrows(NbtPath.PathException.class, () -> NbtPath.set(r, "UUID[0]", DoubleTag.valueOf(1.5)));
        assertEquals(ErrorCode.BAD_VALUE, fractional.code());
        assertTrue(fractional.getMessage().contains("a double"), fractional.getMessage());
        assertThrows(NbtPath.PathException.class, () -> NbtPath.set(r, "UUID[0]", StringTag.valueOf("1")));
        // nothing changed
        assertArrayEquals(new int[]{11, 22, 33, 44}, ((IntArrayTag) r.get("UUID")).getAsIntArray());
    }

    @Test void cannotStepIntoAnArrayElement() {
        var e = assertThrows(NbtPath.PathException.class, () -> NbtPath.get(sample(), "UUID[0].x"));
        assertEquals(ErrorCode.NO_SUCH_PATH, e.code());
        assertTrue(e.getMessage().contains("an int"), e.getMessage());
    }

    @Test void pathErrorsCarryCodes() {
        var syntax = assertThrows(NbtPath.PathException.class, () -> NbtPath.get(sample(), "a..b"));
        assertEquals(ErrorCode.BAD_VALUE, syntax.code());
        var missing = assertThrows(NbtPath.PathException.class, () -> NbtPath.set(sample(), "no.such", IntTag.valueOf(1)));
        assertEquals(ErrorCode.NO_SUCH_PATH, missing.code());
        assertTrue(missing.getMessage().startsWith("No such path"), missing.getMessage());
        var root = assertThrows(NbtPath.PathException.class, () -> NbtPath.delete(sample(), ""));
        assertEquals(ErrorCode.BAD_VALUE, root.code());
    }
}
