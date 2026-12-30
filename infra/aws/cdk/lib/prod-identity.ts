import * as cdk from "aws-cdk-lib";
import * as cognito from "aws-cdk-lib/aws-cognito";

export const prodOrigin = "https://kingdomstack.org";

// No imports from the existing pool. Never output the app client secret.
export class ProdIdentity extends cdk.Stack {
  readonly config: { userPoolId: string; clientId: string; domain: string };

  constructor(app: cdk.App, props: cdk.StackProps) {
    super(app, "KingdomStackIdentityProd", props);
    const pool = new cognito.CfnUserPool(this, "Pool", {
      deletionProtection: "ACTIVE",
      usernameAttributes: ["email"],
      usernameConfiguration: { caseSensitive: false },
      autoVerifiedAttributes: ["email"],
      adminCreateUserConfig: { allowAdminCreateUserOnly: true },
      accountRecoverySetting: { recoveryMechanisms: [{ name: "verified_email", priority: 1 }] },
      mfaConfiguration: "OPTIONAL",
      enabledMfas: ["SOFTWARE_TOKEN_MFA"],
      policies: { passwordPolicy: { minimumLength: 14, requireLowercase: true,
        requireUppercase: true, requireNumbers: true, requireSymbols: true } },
    });
    const client = new cognito.CfnUserPoolClient(this, "Web", {
      userPoolId: pool.ref, generateSecret: true, enableTokenRevocation: true,
      preventUserExistenceErrors: "ENABLED",
      supportedIdentityProviders: ["COGNITO"],
      allowedOAuthFlowsUserPoolClient: true, allowedOAuthFlows: ["code"],
      allowedOAuthScopes: ["openid", "email", "profile"],
      explicitAuthFlows: ["ALLOW_REFRESH_TOKEN_AUTH"],
      callbackUrLs: [prodOrigin + "/api/auth/callback"], logoutUrLs: [prodOrigin + "/"],
    });
    const prefix = "kingdomstack-prod-" + this.account;
    const domain = new cognito.CfnUserPoolDomain(this, "Domain", { userPoolId: pool.ref, domain: prefix });
    for (const resource of [pool, client, domain]) resource.applyRemovalPolicy(cdk.RemovalPolicy.RETAIN);
    // Export both references during preparation. The API switch must not have
    // to update the identity stack in order to synthesize new implicit exports.
    const poolExport = "KingdomStackIdentityProd-PoolId";
    const clientExport = "KingdomStackIdentityProd-ClientId";
    this.config = { userPoolId: cdk.Fn.importValue(poolExport), clientId: cdk.Fn.importValue(clientExport),
      domain: "https://" + prefix + ".auth." + this.region + ".amazoncognito.com" };
    new cdk.CfnOutput(this, "PoolId", { value: pool.ref, exportName: poolExport });
    new cdk.CfnOutput(this, "ClientId", { value: client.ref, exportName: clientExport });
  }
}
