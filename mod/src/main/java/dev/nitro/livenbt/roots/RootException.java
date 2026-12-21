package dev.nitro.livenbt.roots;

import dev.nitro.livenbt.protocol.ErrorCode;

/**
 * A root refused an operation. The message is shown to the user as is, so write it in plain
 * words and say how to fix it. {@link #code()} is the machine code sent next to it.
 */
public final class RootException extends Exception implements ErrorCode.Coded {
    private final ErrorCode code;

    /** A value problem ({@link ErrorCode#BAD_VALUE}), the most common case. */
    public RootException(String message) { this(ErrorCode.BAD_VALUE, message); }

    public RootException(String message, Throwable cause) { this(ErrorCode.BAD_VALUE, message, cause); }

    public RootException(ErrorCode code, String message) {
        super(message);
        this.code = code;
    }

    public RootException(ErrorCode code, String message, Throwable cause) {
        super(message, cause);
        this.code = code;
    }

    @Override public ErrorCode code() { return code; }
}
