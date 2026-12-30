// The release phase comes only from a tracked file, never a context default or SSM.
// After cutover the normal entry point cannot select the legacy client.
export function identityMode(phase: unknown, context: unknown) {
  if (phase !== "review" && phase !== "isolated") throw Error("Invalid identity release");
  if (context !== undefined && context !== "prepare" && context !== "isolated") throw Error("Invalid identity93 mode");
  if (phase === "isolated") {
    if (context === "prepare") throw Error("Shared production wiring retired");
    return "isolated";
  }
  return context;
}
