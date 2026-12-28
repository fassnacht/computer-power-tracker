using System.Security.Cryptography.X509Certificates;
using Cpt.Mqtt;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Unit tests for the managed CA-anchor re-validation core (ticket #33, Windows fix):
/// <see cref="MqttPublisher.ChainsToCaAnchor"/> decides trust against the configured
/// <c>mqtt.ca_certificate</c> anchors independently of the TLS stack's own handshake
/// validation (which on Windows/Schannel may not consult custom trust stores). Pure
/// certificate math — no broker, no network, deterministic on every OS. The end-to-end
/// wiring is covered by the TLS integration tests.
/// </summary>
public class MqttPublisherCaAnchorTests
{
    [Fact]
    public void SelfSignedCertificate_InAnchorStore_IsTrusted()
    {
        // The exact production scenario of the integration tests: the broker's
        // self-signed certificate, pinned via mqtt.ca_certificate.
        using var certificate = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();
        var anchors = new X509Certificate2Collection(certificate);

        Assert.True(MqttPublisher.ChainsToCaAnchor(certificate, peerChain: null, anchors));
    }

    [Fact]
    public void LeafSignedByConfiguredCa_IsTrusted()
    {
        // The common private-CA deployment: the broker certificate is signed by the
        // operator's CA — exactly what the anchor file contains.
        var (root, leaf) = MqttTestInfrastructure.CreatePrivateCaAndLeaf();
        using (root)
        using (leaf)
        {
            var anchors = new X509Certificate2Collection(root);

            Assert.True(MqttPublisher.ChainsToCaAnchor(leaf, peerChain: null, anchors));
        }
    }

    [Fact]
    public void LeafFromUnrelatedCa_IsRejected()
    {
        // The re-validation is the CONFIGURED trust boundary, not "accept anything":
        // a certificate from a different CA must not chain to the pinned anchor.
        var (root, leaf) = MqttTestInfrastructure.CreatePrivateCaAndLeaf();
        using var unrelatedCa = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();
        using (root)
        using (leaf)
        {
            var anchors = new X509Certificate2Collection(unrelatedCa);

            Assert.False(MqttPublisher.ChainsToCaAnchor(leaf, peerChain: null, anchors));
        }
    }

    [Fact]
    public void PeerFabricatedChain_WithUnrelatedAnchor_IsRejected()
    {
        // ExtraStore poisoning attempt: the peer presents a complete chain (leaf +
        // intermediate) from an UNRELATED CA, while the configured anchor is a different
        // CA's root. ExtraStore entries only extend a chain that must still TERMINATE at
        // an anchor — peer material can never become a trusted root (CustomRootTrust),
        // and every link is signature-verified, so the fabricated chain must not pass.
        var (anchorCaRoot, _) = MqttTestInfrastructure.CreatePrivateCaAndLeaf();
        var (unrelatedRoot, unrelatedIntermediate, unrelatedLeaf) = MqttTestInfrastructure.CreateCaChain();
        using var peerChain = new X509Chain();
        using (anchorCaRoot)
        using (unrelatedRoot)
        using (unrelatedIntermediate)
        using (unrelatedLeaf)
        {
            peerChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            peerChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            peerChain.ChainPolicy.CustomTrustStore.Add(unrelatedRoot);
            peerChain.ChainPolicy.ExtraStore.Add(unrelatedIntermediate);
            Assert.True(peerChain.Build(unrelatedLeaf)); // the fabricated chain builds against ITS OWN CA

            var anchors = new X509Certificate2Collection(anchorCaRoot); // the CONFIGURED anchor — a different CA

            Assert.False(MqttPublisher.ChainsToCaAnchor(unrelatedLeaf, peerChain, anchors));
        }
    }

    [Fact]
    public void IntermediateFromPeerChain_IsTrusted()
    {
        // Three-level PKI (root → intermediate → leaf): the intermediate arrives via the
        // handshake's chain elements and must be usable from the ExtraStore to complete
        // the chain to the pinned root. The peer chain is fabricated the way a handshake
        // presents it: a successfully built [leaf, intermediate, root] chain.
        var (root, intermediate, leaf) = MqttTestInfrastructure.CreateCaChain();
        using var peerChain = new X509Chain();
        using (root)
        using (intermediate)
        using (leaf)
        {
            peerChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            // NoCheck mirrors ChainsToCaAnchor's own policy: a CDP-less test PKI would
            // otherwise flag RevocationStatusUnknown under the default Online mode
            // (observed on the .NET Unix engine) and fail the build on a structurally
            // complete chain.
            peerChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            peerChain.ChainPolicy.CustomTrustStore.Add(root);
            peerChain.ChainPolicy.ExtraStore.Add(intermediate);
            Assert.True(peerChain.Build(leaf)); // a realistic handshake chain

            var anchors = new X509Certificate2Collection(root);

            Assert.True(MqttPublisher.ChainsToCaAnchor(leaf, peerChain, anchors));
        }
    }
}
