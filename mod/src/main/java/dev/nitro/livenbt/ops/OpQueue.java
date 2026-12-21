package dev.nitro.livenbt.ops;

import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.atomic.AtomicInteger;

/** Hands ops from the WebSocket thread to the server thread. */
public final class OpQueue {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");
    private final ConcurrentLinkedQueue<Runnable> queue = new ConcurrentLinkedQueue<>();
    private final AtomicInteger pending = new AtomicInteger();

    /** Upper bound on ops applied per tick; the rest stay queued for the next tick. */
    private static final int MAX_OPS_PER_TICK = 1024;

    /**
     * Client requests beyond this many waiting ones are refused with {@code busy} instead of
     * queued, so a flooding client cannot grow the queue without bound (about 10 s of work at the
     * per-tick drain limit).
     */
    public static final int MAX_PENDING = 10_000;

    /** Any thread. Always queues (internal clean-up work that must not be dropped). */
    public void submit(Runnable op) {
        pending.incrementAndGet();
        queue.add(op);
    }

    /**
     * Any thread. Queues a client request unless {@link #MAX_PENDING} are already waiting.
     *
     * @return false when the queue is full and the op was not queued
     */
    public boolean offer(Runnable op) {
        if (pending.get() >= MAX_PENDING) return false;
        submit(op);
        return true;
    }

    /** Ops waiting for the server thread. */
    public int pending() { return pending.get(); }

    /** Server thread, once per tick. A throwing op never kills the drain. */
    public void drainAll() {
        Runnable op;
        int drained = 0;
        while (drained < MAX_OPS_PER_TICK && (op = queue.poll()) != null) {
            pending.decrementAndGet();
            drained++;
            try {
                op.run();
            } catch (Throwable t) {
                LOG.error("LiveNBT: a request failed inside the agent (the game is fine; the app got an error reply)", t);
            }
        }
        if (drained == MAX_OPS_PER_TICK && !queue.isEmpty()) {
            LOG.warn("LiveNBT: more than {} requests arrived in one tick; the rest wait for the next tick", MAX_OPS_PER_TICK);
        }
    }
}
