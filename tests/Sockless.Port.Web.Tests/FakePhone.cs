using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sockless.Port.Web.Tests;

/// <summary>A phone with a passkey (WebAuthn, ES256), written here so that the app isn't checked against itself.</summary>
internal sealed class FakePhone(string host = "localhost") : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _id = RandomNumberGenerator.GetBytes(32);
    private byte[] _user = [];
    private uint _count;

    /// <summary>Whether it checked a fingerprint, face or PIN.</summary>
    public bool Verifies { get; set; } = true;
    public string Origin { get; set; } = $"http://{host}";

    public void Dispose() => _key.Dispose();

    /// <summary>What navigator.credentials.create() gives back.</summary>
    public string Create(string options)
    {
        var asked = JsonNode.Parse(options)!;
        _user = Base64Url.DecodeFromChars((string)asked["user"]!["id"]!);
        var point = _key.ExportParameters(false).Q;
        // The public key in COSE: type EC2, ES256, curve P-256, x and y.
        byte[] cose = [0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. point.X!, 0x22, 0x58, 0x20, .. point.Y!];
        byte[] data = [.. Data(0x40), .. new byte[16], 0, (byte)_id.Length, .. _id, .. cose];
        // The attestation in CBOR: no statement about the maker.
        byte[] attestation = [0xA3, .. Text("fmt"), .. Text("none"), .. Text("attStmt"), 0xA0, .. Text("authData"), 0x58, (byte)data.Length, .. data];
        return Answer(new() { ["clientDataJSON"] = Encode(Client("webauthn.create", asked)), ["attestationObject"] = Encode(attestation), ["transports"] = new JsonArray("internal") });
    }

    /// <summary>What navigator.credentials.get() gives back.</summary>
    public string Get(string options)
    {
        var client = Client("webauthn.get", JsonNode.Parse(options)!);
        _count++;
        var data = Data(0);
        var signature = _key.SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return Answer(new() { ["clientDataJSON"] = Encode(client), ["authenticatorData"] = Encode(data), ["signature"] = Encode(signature), ["userHandle"] = Encode(_user) });
    }

    private byte[] Data(byte flags)
    {
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, _count);
        return [.. SHA256.HashData(Encoding.UTF8.GetBytes(host)), (byte)(flags | 0x01 | (Verifies ? 0x04 : 0)), .. count];
    }

    private byte[] Client(string type, JsonNode asked) =>
        JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = (string)asked["challenge"]!, origin = Origin, crossOrigin = false });

    private string Answer(JsonObject response) =>
        new JsonObject { ["id"] = Encode(_id), ["rawId"] = Encode(_id), ["type"] = "public-key", ["response"] = response, ["clientExtensionResults"] = new JsonObject() }.ToJsonString();

    private static byte[] Text(string text) => [(byte)(0x60 + text.Length), .. Encoding.ASCII.GetBytes(text)];
    private static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);
}
