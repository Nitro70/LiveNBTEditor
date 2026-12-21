package dev.nitro.livenbt.attach;

import com.sun.tools.attach.VirtualMachine;

/**
 * Standalone launcher for the "arg-less" flow: attach to an already-running JVM by pid and load an
 * agent jar into it via the JVM Dynamic Attach API, with no {@code -javaagent} argument and no
 * launcher profile edits. The desktop app invokes this with Minecraft's OWN bundled Java (which ships
 * the {@code jdk.attach} module), so nothing external is required.
 *
 * <pre>java -cp livenbt-agent.jar dev.nitro.livenbt.attach.SelfAttach &lt;pid&gt; &lt;agent-jar-path&gt; [agent-options]</pre>
 *
 * <p>The optional third argument is passed verbatim as the agent's options string (what its
 * {@code agentmain(String args, Instrumentation)} receives), the same as the text after {@code =} in
 * {@code -javaagent:jar=options}. This lets the app inject third-party agent jars that need options.
 * With two arguments the agent is loaded without options, exactly as before.
 *
 * Exit codes: 0 attached, 1 attach/load failed, 2 bad arguments.
 */
public final class SelfAttach {
    private SelfAttach() {}

    public static void main(String[] args) {
        if (args.length < 2 || args.length > 3) {
            System.err.println("usage: SelfAttach <pid> <agent-jar-path> [agent-options]");
            System.exit(2);
            return;
        }
        String pid = args[0];
        String agentJar = args[1];
        String options = args.length == 3 ? args[2] : null;
        try {
            VirtualMachine vm = VirtualMachine.attach(pid);
            try {
                if (options == null) vm.loadAgent(agentJar);
                else vm.loadAgent(agentJar, options);
            } finally {
                vm.detach();
            }
            System.out.println("LiveNBT: attached to pid " + pid);
        } catch (Exception e) {
            System.err.println("LiveNBT: attach failed: " + e.getMessage());
            System.exit(1);
        }
    }
}
