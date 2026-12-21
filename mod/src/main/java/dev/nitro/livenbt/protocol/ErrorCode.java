package dev.nitro.livenbt.protocol;

import java.util.Locale;

/**
 * Machine-readable error codes sent as {@code "code"} next to the human {@code "error"} text in
 * every failed reply. Additive: clients that predate codes keep reading {@code error}. The wire
 * form is the lower-case name ({@code NO_SUCH_PATH} is {@code "no_such_path"}).
 */
public enum ErrorCode {
    /** A request other than auth arrived before a successful auth. */
    NOT_AUTHENTICATED,
    /** auth with a token that does not match config/livenbt.json. */
    BAD_TOKEN,
    /** The root id is malformed or names a dimension that does not exist. */
    NO_SUCH_ROOT,
    /** Nothing at that path (missing key, index past the end, wrong container type). */
    NO_SUCH_PATH,
    /** The player (or inventory) root names someone who is not online. */
    PLAYER_OFFLINE,
    /** The value or request is malformed, out of range, or the game refused it. */
    BAD_VALUE,
    /** The path exists but cannot be changed (for example time.day). */
    READ_ONLY,
    /** Unknown op, or an op this root does not support (add/delete on world roots). */
    UNSUPPORTED,
    /** A request or a watched value is over the agent's size budget. */
    TOO_LARGE,
    /** The agent is overloaded (too many watches, request backlog). Retry later or do less. */
    BUSY,
    /** A bug or unexpected failure inside the agent; the game log has the details. */
    INTERNAL;

    /** The wire spelling, e.g. {@code "no_such_path"}. */
    public String wire() {
        return name().toLowerCase(Locale.ROOT);
    }

    /** Implemented by exceptions that know which code they map to. */
    public interface Coded {
        ErrorCode code();
    }
}
