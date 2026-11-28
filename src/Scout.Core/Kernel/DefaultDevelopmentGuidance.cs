namespace Scout.Core.Kernel;

/// <summary>Reference practices used when a project has no detected conventions.</summary>
internal static class DefaultDevelopmentGuidance
{
    internal const string RelativePath = "conventions/reference.md";

    internal const string Markdown = """
        # Reference practices

        These are Scout's starting suggestions. Project instructions, approved rules, existing behavior
        and evidence from nearby code take precedence. They are not detected project conventions.

        ## Before editing

        - Identify the normal entry point, callers, existing behavior and relevant tests.
        - Inspect neighboring modules and preserve their contracts, data shapes and error behavior.
        - Trace external boundaries and dependencies before changing a shared interface.

        ## Structure

        - Keep related behavior together and separate domain decisions from I/O at existing boundaries.
        - Use names that describe purpose and match the terminology already used by the project.
        - Prefer small, cohesive units and direct control flow. Introduce an abstraction when it removes
          demonstrated duplication or represents a stable boundary.

        ## Data and failures

        - Validate untrusted inputs at the boundary and handle missing, malformed and legacy data.
        - Keep state consistent when work fails or is retried. Use existing transaction and concurrency
          mechanisms where applicable.
        - Preserve compatibility unless the requested change explicitly alters a contract.

        ## Verification

        - Run the project's relevant checks and tests. Add a focused regression test when existing checks
          would miss the behavior being changed.
        - Exercise normal and meaningful failure paths. For interface changes, verify the normal entry point.
        - Report what was verified, any unresolved failures and important assumptions.
        """;
}
