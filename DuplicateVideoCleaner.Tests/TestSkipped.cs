// Thrown by a test whose prerequisites (extra volumes, a real ffprobe) are not configured.
// The runner reports it as skipped, never as passed; --require-integration turns skips into failures.
internal sealed class TestSkipped(string reason) : Exception(reason);
