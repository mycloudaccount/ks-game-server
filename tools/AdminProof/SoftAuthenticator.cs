using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AdminProof;

// A software WebAuthn authenticator for the offline proof: a real P-256 key, "none" attestation, real authenticator
// data and signatures, so the server's Fido2NetLib verification runs unchanged. The knobs make it misbehave on purpose.
internal sealed class SoftAuthenticator
{
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);
    public byte[] UserHandle { get; private set; } = [];
    public uint Counter { get; set; }
    private static string B64(byte[] b) => System.Buffers.Text.Base64Url.EncodeToString(b);

    private static byte[] RpHash(string rpId) => SHA256.HashData(Encoding.UTF8.GetBytes(rpId));

    private static byte[] ClientData(string type, string challenge, string origin) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin, crossOrigin = false }));

    private byte[] CoseKey()
    {
        var p = key.ExportParameters(false);
        var w = new CborWriter(CborConformanceMode.Ctap2Canonical);
        w.WriteStartMap(5);
        w.WriteInt32(1); w.WriteInt32(2);    // kty: EC2
        w.WriteInt32(3); w.WriteInt32(-7);   // alg: ES256
        w.WriteInt32(-1); w.WriteInt32(1);   // crv: P-256
        w.WriteInt32(-2); w.WriteByteString(p.Q.X!);
        w.WriteInt32(-3); w.WriteByteString(p.Q.Y!);
        w.WriteEndMap();
        return w.Encode();
    }

    private byte[] AuthData(string rpId, bool userVerified, bool attested)
    {
        var flags = (byte)(0x01 | (userVerified ? 0x04 : 0) | (attested ? 0x40 : 0));
        var counter = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(counter, Counter);
        var data = new List<byte>(RpHash(rpId)) { flags };
        data.AddRange(counter);
        if (attested)
        {
            data.AddRange(new byte[16]); // AAGUID
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)CredentialId.Length);
            data.AddRange(length);
            data.AddRange(CredentialId);
            data.AddRange(CoseKey());
        }
        return [.. data];
    }

    /// <summary>navigator.credentials.create for the server's options; returns the JSON a browser would send.</summary>
    public JsonObject Create(JsonElement options, string origin, string? rpIdOverride = null, bool userVerified = true)
    {
        UserHandle = System.Buffers.Text.Base64Url.DecodeFromChars(options.GetProperty("user").GetProperty("id").GetString()!);
        var rpId = rpIdOverride ?? options.GetProperty("rp").GetProperty("id").GetString()!;
        var w = new CborWriter(CborConformanceMode.Ctap2Canonical);
        w.WriteStartMap(3);
        w.WriteTextString("fmt"); w.WriteTextString("none");
        w.WriteTextString("attStmt"); w.WriteStartMap(0); w.WriteEndMap();
        w.WriteTextString("authData"); w.WriteByteString(AuthData(rpId, userVerified, attested: true));
        w.WriteEndMap();
        return new JsonObject
        {
            ["id"] = B64(CredentialId), ["rawId"] = B64(CredentialId), ["type"] = "public-key",
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = B64(ClientData("webauthn.create", options.GetProperty("challenge").GetString()!, origin)),
                ["attestationObject"] = B64(w.Encode()),
                ["transports"] = new JsonArray("internal"),
            },
            ["clientExtensionResults"] = new JsonObject(),
        };
    }

    /// <summary>navigator.credentials.get for the server's options.</summary>
    public JsonObject Get(JsonElement options, string origin, string rpId, bool userVerified = true, byte[]? userHandle = null)
    {
        Counter++;
        var authData = AuthData(rpId, userVerified, attested: false);
        var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!, origin);
        var signature = key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence);
        return new JsonObject
        {
            ["id"] = B64(CredentialId), ["rawId"] = B64(CredentialId), ["type"] = "public-key",
            ["response"] = new JsonObject
            {
                ["authenticatorData"] = B64(authData),
                ["clientDataJSON"] = B64(clientData),
                ["signature"] = B64(signature),
                ["userHandle"] = B64(userHandle ?? UserHandle),
            },
            ["clientExtensionResults"] = new JsonObject(),
        };
    }
}
