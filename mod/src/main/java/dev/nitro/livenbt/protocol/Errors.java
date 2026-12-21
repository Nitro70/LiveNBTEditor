package dev.nitro.livenbt.protocol;

/**
 * Turns any failure inside a request into the code and plain message the client gets. Exceptions
 * that know their code ({@link ErrorCode.Coded}) keep it and their message; a bad value node from
 * {@link NbtJson} is {@code bad_value}; anything else is {@code internal}.
 */
public final class Errors {
    private Errors() {}

    public record Failure(ErrorCode code, String message) {}

    public static Failure describe(Throwable e) {
        String msg = e.getMessage();
        if (e instanceof ErrorCode.Coded c) {
            return new Failure(c.code(), msg == null ? e.toString() : msg);
        }
        if (e instanceof IllegalArgumentException) {
            return new Failure(ErrorCode.BAD_VALUE, "That value could not be read: " + (msg == null ? e.toString() : msg)
                    + ". Values are typed nodes such as {\"t\":\"int\",\"v\":5}.");
        }
        return new Failure(ErrorCode.INTERNAL, "Something went wrong inside the LiveNBT agent (" + e
                + "). Try again; if it keeps happening, the game log has the details on lines from livenbt.");
    }

    // ---- plain messages shared by the server and the tests ----

    public static final String NOT_AUTHENTICATED =
            "Not authenticated yet. Send auth with the token from config/livenbt.json first.";
    public static final String BAD_TOKEN =
            "Wrong token. Use the token from config/livenbt.json in the game or server folder"
                    + " (Attach in the LiveNBT app fills it in for you).";
    public static final String REQUEST_TOO_LARGE =
            "That request is too large (over 1 MiB of text). Send smaller edits, for example one list entry at a time.";
    public static final String MISSING_VALUE =
            "This op needs a 'value' node, for example {\"t\":\"int\",\"v\":5}.";

    public static String badRequest(String detail) {
        return "That request could not be read: " + detail + ". Requests are JSON objects like {\"id\":1,\"op\":\"roots\"}.";
    }

    public static String unknownOp(String op, String agentVersion) {
        String shown = op.length() > 40 ? op.substring(0, 40) + "..." : op;
        return "Unknown op \"" + shown + "\". This agent (" + agentVersion + ") understands auth, roots, info, get,"
                + " set, add, delete, watch, unwatch and registry. Update the LiveNBT agent if the app needs more.";
    }

    public static String tooManyWatches(int max) {
        return "You are already watching " + max + " values on this connection, the most allowed. Unwatch some first.";
    }

    public static String busy(int pending) {
        return "The game is busy: " + pending + " requests are already waiting. Wait a moment and try again.";
    }

    public static String noSuchPath(String path) {
        String shown = path.length() > 200 ? path.substring(0, 200) + "..." : path;
        return "No such path: " + shown + ". It does not exist in this root right now; reload the tree to see what is there.";
    }
}
