// Standalone entry point. No API assets, lookups, Lambda or deployment credentials.
import * as cdk from "aws-cdk-lib";
import { ProdIdentity } from "../lib/prod-identity.js";

const app = new cdk.App({ autoSynth: false });
const stack = new ProdIdentity(app, {
  env: { account: "897154406373", region: "us-east-1" },
  synthesizer: new cdk.BootstraplessSynthesizer(),
  tags: { app: "kingdom-stack", env: "prod" },
});
process.stdout.write(JSON.stringify(app.synth().getStackArtifact(stack.artifactId).template) + "\n");
