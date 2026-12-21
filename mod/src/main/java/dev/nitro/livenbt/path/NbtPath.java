package dev.nitro.livenbt.path;

import dev.nitro.livenbt.protocol.ErrorCode;
import net.minecraft.nbt.ByteArrayTag;
import net.minecraft.nbt.ByteTag;
import net.minecraft.nbt.CollectionTag;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.IntArrayTag;
import net.minecraft.nbt.IntTag;
import net.minecraft.nbt.ListTag;
import net.minecraft.nbt.LongArrayTag;
import net.minecraft.nbt.LongTag;
import net.minecraft.nbt.Tag;

import java.util.ArrayList;
import java.util.List;

/**
 * Minimal NBT path engine: dotted names + [index]. An index works on lists and on the three
 * number arrays (byte, int and long arrays), so {@code UUID[0]} reads, sets and deletes one
 * element. v1 limitation: names cannot contain '.' or '[' (no quoting support).
 */
public final class NbtPath {
    private NbtPath() {}

    /** A path problem. Messages are shown to the user as is. */
    public static final class PathException extends Exception implements ErrorCode.Coded {
        private final ErrorCode code;
        /** Nothing at that path ({@link ErrorCode#NO_SUCH_PATH}). */
        public PathException(String message) { this(ErrorCode.NO_SUCH_PATH, message); }
        public PathException(ErrorCode code, String message) {
            super(message);
            this.code = code;
        }
        @Override public ErrorCode code() { return code; }
    }

    private static PathException syntax(String why, String path) {
        return new PathException(ErrorCode.BAD_VALUE, "The path \"" + brief(path) + "\" is not valid: " + why
                + ". Paths look like abilities.mayfly or Inventory[3].count.");
    }

    private static PathException missing(String path, String why) {
        return new PathException(ErrorCode.NO_SUCH_PATH, "No such path: " + brief(path) + " (" + why + ").");
    }

    private static String brief(String path) {
        return path != null && path.length() > 200 ? path.substring(0, 200) + "..." : String.valueOf(path);
    }

    /** Steps are String (compound key) or Integer (list or array index). */
    static List<Object> parse(String path) throws PathException {
        if (path == null) throw new PathException(ErrorCode.BAD_VALUE, "No path given. Use \"\" for the whole root.");
        List<Object> steps = new ArrayList<>();
        int i = 0, n = path.length();
        boolean expectName = true;
        while (i < n) {
            char c = path.charAt(i);
            if (c == '[') {
                if (expectName && !steps.isEmpty()) throw syntax("'[' right after '.'", path);
                int close = path.indexOf(']', i);
                if (close < 0) throw syntax("a '[' is never closed with ']'", path);
                String num = path.substring(i + 1, close);
                int idx;
                try { idx = Integer.parseInt(num); } catch (NumberFormatException e) {
                    throw syntax("the index [" + (num.length() > 20 ? num.substring(0, 20) + "..." : num)
                            + "] is not a whole number", path);
                }
                if (idx < 0) throw syntax("indexes start at [0], negative ones do not exist", path);
                steps.add(idx);
                i = close + 1;
                expectName = false;
            } else if (c == '.') {
                if (expectName) throw syntax("a name is empty (two dots in a row, or a leading dot)", path);
                i++;
                expectName = true;
            } else {
                if (!expectName && !steps.isEmpty() && steps.getLast() instanceof Integer)
                    throw syntax("a '.' is missing between ']' and the next name", path);
                int end = i;
                while (end < n && path.charAt(end) != '.' && path.charAt(end) != '[') end++;
                steps.add(path.substring(i, end));
                i = end;
                expectName = false;
            }
        }
        if (expectName && !steps.isEmpty()) throw syntax("it ends with '.'", path);
        return steps;
    }

    /** Returns the tag at path, or null if any step is missing. Root itself for "". */
    public static Tag get(CompoundTag root, String path) throws PathException {
        Tag current = root;
        for (Object step : parse(path)) {
            current = step(current, step, path);
            if (current == null) return null;
        }
        return current;
    }

    public static void set(CompoundTag root, String path, Tag value) throws PathException {
        if (value == null) throw new PathException(ErrorCode.BAD_VALUE, "No value given for " + brief(path) + ".");
        Parent p = resolveParent(root, path);
        if (p.container instanceof CompoundTag c && p.last instanceof String name) {
            c.put(name, value);
        } else if (p.container instanceof ListTag list && p.last instanceof Integer idx) {
            if (idx < list.size()) list.set(idx, value);
            else if (idx == list.size()) list.add(value);
            else throw outOfRange(path, idx, list.size(), true);
        } else if (isArray(p.container) && p.last instanceof Integer idx) {
            CollectionTag array = (CollectionTag) p.container;
            Tag element = arrayElement(p.container, value, path);
            if (idx < array.size()) array.setTag(idx, element);
            else if (idx == array.size()) array.addTag(idx, element);
            else throw outOfRange(path, idx, array.size(), true);
        } else {
            throw mismatch(path, p.last, p.container);
        }
    }

    public static void add(CompoundTag root, String path, Tag value) throws PathException {
        if (value == null) throw new PathException(ErrorCode.BAD_VALUE, "No value given for " + brief(path) + ".");
        Tag target = get(root, path);
        if (target instanceof ListTag list) {
            list.add(value);
            return;
        }
        if (isArray(target)) {
            CollectionTag array = (CollectionTag) target;
            array.addTag(array.size(), arrayElement(target, value, path + "[" + array.size() + "]"));
            return;
        }
        if (target != null) throw new PathException(ErrorCode.BAD_VALUE, brief(path)
                + " already exists and is not a list, so add cannot append to it. Use set to replace it.");
        Parent p = resolveParent(root, path);
        if (p.container instanceof CompoundTag c && p.last instanceof String name) {
            c.put(name, value);
        } else {
            throw new PathException(ErrorCode.BAD_VALUE, "add cannot create " + brief(path)
                    + ". To add to a list use the list's own path (add appends); to set one entry use set.");
        }
    }

    public static void delete(CompoundTag root, String path) throws PathException {
        Parent p = resolveParent(root, path);
        if (p.container instanceof CompoundTag c && p.last instanceof String name) {
            if (!c.contains(name)) throw missing(path, "there is no key '" + name + "', so there is nothing to delete");
            c.remove(name);
        } else if (p.container instanceof ListTag list && p.last instanceof Integer idx) {
            if (idx >= list.size()) throw outOfRange(path, idx, list.size(), false);
            list.remove((int) idx);
        } else if (isArray(p.container) && p.last instanceof Integer idx) {
            CollectionTag array = (CollectionTag) p.container;
            if (idx >= array.size()) throw outOfRange(path, idx, array.size(), false);
            array.remove(idx);
        } else {
            throw mismatch(path, p.last, p.container);
        }
    }

    private record Parent(Tag container, Object last) {}

    private static Parent resolveParent(CompoundTag root, String path) throws PathException {
        List<Object> steps = parse(path);
        if (steps.isEmpty()) throw new PathException(ErrorCode.BAD_VALUE,
                "The whole root cannot be replaced or deleted. Change one of its entries instead.");
        Tag current = root;
        for (int i = 0; i < steps.size() - 1; i++) {
            current = step(current, steps.get(i), path);
            if (current == null) throw missing(path, "there is nothing at " + describe(steps.get(i)));
        }
        return new Parent(current, steps.getLast());
    }

    /** One navigation step; null if a key/index is absent; PathException on container-type mismatch. */
    private static Tag step(Tag container, Object step, String path) throws PathException {
        if (step instanceof String name) {
            if (!(container instanceof CompoundTag c)) throw mismatch(path, step, container);
            return c.get(name);
        }
        int idx = (Integer) step;
        if (container instanceof ListTag list) return idx < list.size() ? list.get(idx) : null;
        if (isArray(container)) {
            CollectionTag array = (CollectionTag) container;
            return idx < array.size() ? array.get(idx) : null;
        }
        throw mismatch(path, step, container);
    }

    private static boolean isArray(Tag tag) {
        return tag instanceof ByteArrayTag || tag instanceof IntArrayTag || tag instanceof LongArrayTag;
    }

    /**
     * The element tag to store in {@code array}: any whole-number node (byte, short, int, long)
     * whose value fits the array's element type. Anything else is refused rather than truncated.
     */
    static Tag arrayElement(Tag array, Tag value, String path) throws PathException {
        String kind;
        long min, max;
        if (array instanceof ByteArrayTag) { kind = "byte"; min = Byte.MIN_VALUE; max = Byte.MAX_VALUE; }
        else if (array instanceof IntArrayTag) { kind = "int"; min = Integer.MIN_VALUE; max = Integer.MAX_VALUE; }
        else { kind = "long"; min = Long.MIN_VALUE; max = Long.MAX_VALUE; }
        byte id = value.getId();
        boolean whole = id == Tag.TAG_BYTE || id == Tag.TAG_SHORT || id == Tag.TAG_INT || id == Tag.TAG_LONG;
        long v = whole ? value.asLong().orElse(0L) : 0L;
        if (!whole || v < min || v > max) {
            throw new PathException(ErrorCode.BAD_VALUE, brief(path) + " is an entry of " + article(kind + " array")
                    + ", so it needs a whole number from " + min + " to " + max + "; got "
                    + (whole ? Long.toString(v) : article(typeName(value))) + ".");
        }
        return switch (kind) {
            case "byte" -> ByteTag.valueOf((byte) v);
            case "int" -> IntTag.valueOf((int) v);
            default -> LongTag.valueOf(v);
        };
    }

    private static PathException outOfRange(String path, int idx, int size, boolean forSet) {
        String allowed = size == 0
                ? (forSet ? "it is empty, so only [0] (to add the first entry) works" : "it is empty")
                : forSet ? "it has " + size + " entries, so use [0] to [" + (size - 1) + "], or [" + size + "] to add one"
                         : "it has " + size + " entries, so use [0] to [" + (size - 1) + "]";
        return missing(path, "index [" + idx + "] is past the end: " + allowed);
    }

    private static PathException mismatch(String path, Object step, Tag container) {
        String want = step instanceof Integer ? "a list or array" : "a compound";
        return missing(path, describe(step) + " needs " + want + " to look in, but that part is "
                + article(typeName(container)));
    }

    private static String describe(Object step) {
        return step instanceof Integer i ? "[" + i + "]" : "'" + step + "'";
    }

    private static String article(String noun) {
        if (noun.equals("nothing")) return noun;
        return ("aeiou".indexOf(noun.charAt(0)) >= 0 ? "an " : "a ") + noun;
    }

    /** A friendly NBT type name: "int", "int array", "compound", ... */
    static String typeName(Tag tag) {
        if (tag == null) return "nothing";
        return switch (tag.getId()) {
            case Tag.TAG_BYTE -> "byte";
            case Tag.TAG_SHORT -> "short";
            case Tag.TAG_INT -> "int";
            case Tag.TAG_LONG -> "long";
            case Tag.TAG_FLOAT -> "float";
            case Tag.TAG_DOUBLE -> "double";
            case Tag.TAG_STRING -> "string";
            case Tag.TAG_BYTE_ARRAY -> "byte array";
            case Tag.TAG_INT_ARRAY -> "int array";
            case Tag.TAG_LONG_ARRAY -> "long array";
            case Tag.TAG_LIST -> "list";
            case Tag.TAG_COMPOUND -> "compound";
            default -> tag.getType().getName();
        };
    }
}
