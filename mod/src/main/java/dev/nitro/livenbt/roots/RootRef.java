package dev.nitro.livenbt.roots;

import dev.nitro.livenbt.protocol.ErrorCode;

public record RootRef(Kind kind, String name) {
    public enum Kind { PLAYER, WORLD, INVENTORY }

    private static final String FORMS =
            "Use player:<name>, world:<dimension> (for example world:minecraft:overworld) or inventory:<name>.";

    public static RootRef parse(String rootId) throws RootException {
        if (rootId == null || rootId.isEmpty())
            throw new RootException(ErrorCode.NO_SUCH_ROOT, "No root given. " + FORMS);
        if (rootId.startsWith("player:") && rootId.length() > 7)
            return new RootRef(Kind.PLAYER, rootId.substring(7));
        if (rootId.startsWith("world:") && rootId.length() > 6)
            return new RootRef(Kind.WORLD, rootId.substring(6));
        if (rootId.startsWith("inventory:") && rootId.length() > 10)
            return new RootRef(Kind.INVENTORY, rootId.substring(10));
        String shown = rootId.length() > 100 ? rootId.substring(0, 100) + "..." : rootId;
        throw new RootException(ErrorCode.NO_SUCH_ROOT, "Unknown root \"" + shown + "\". " + FORMS);
    }

    /**
     * The plain message for a player or inventory root whose player is not in the game. Keeps the
     * words "not online" because apps from before error codes look for them.
     */
    public static String offlineMessage(String playerName) {
        return playerName + " is not online right now. Wait until they join the game, then refresh the player list.";
    }
}
