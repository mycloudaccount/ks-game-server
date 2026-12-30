// Pure planner for an owner-controlled, in-memory operation. No CLI, file output or credentials.
// Never serialize the Describe response. Only known UpdateUserPoolClient fields survive.
const fields = new Set(("UserPoolId ClientId ClientName RefreshTokenValidity AccessTokenValidity IdTokenValidity " +
  "TokenValidityUnits ReadAttributes WriteAttributes ExplicitAuthFlows SupportedIdentityProviders CallbackURLs " +
  "LogoutURLs DefaultRedirectURI AllowedOAuthFlows AllowedOAuthScopes AllowedOAuthFlowsUserPoolClient " +
  "AnalyticsConfiguration PreventUserExistenceErrors EnableTokenRevocation EnablePropagateAdditionalUserContextData " +
  "AuthSessionValidity RefreshTokenRotation").split(" "));
const readOnly = new Set(["ClientSecret", "ClientSecretArn", "CreationDate", "LastModifiedDate"]);
const prod = "https://kingdomstack.org";
const dev = "https://dn2b9xiqserj6.cloudfront.net";

export function retirementPlan(client) {
  if (client.UserPoolId !== "us-east-1_1mHZH5Kn6" || client.ClientId !== "4v0ndv46h41s4gojcbfou39njl")
    throw Error("Unexpected client");
  if (Object.keys(client).some(k => !fields.has(k) && !readOnly.has(k))) throw Error("Unreviewed client field");
  const update = Object.fromEntries(Object.entries(client).filter(([k]) => fields.has(k)));
  for (const [field, suffix] of [["CallbackURLs", "/api/auth/callback"], ["LogoutURLs", "/"]]) {
    const urls = client[field];
    if (!Array.isArray(urls) || !urls.includes(dev + suffix) || !urls.includes(prod + suffix) ||
        new Set(urls).size !== urls.length) throw Error("URL inventory drift");
    const keep = urls.filter(url => url !== prod + suffix);
    if (keep.some(url => url !== dev + suffix && !["http://localhost:4000", "http://localhost:5173"].some(base => url === base + suffix)))
      throw Error("Unclassified URL");
    update[field] = keep;
  }
  if (client.DefaultRedirectURI && !update.CallbackURLs.includes(client.DefaultRedirectURI))
    throw Error("Default redirect requires separate decision");
  return update;
}
