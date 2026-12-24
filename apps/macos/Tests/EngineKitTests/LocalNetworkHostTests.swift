import Testing
@testable import EngineKit

/// Whether a translation server keeps the text on this computer / network or sends it over the internet.
@Suite struct LocalNetworkHostTests {
    @Test func localHostsAreRecognized() {
        for host in [
            "localhost", "127.0.0.1", "127.8.9.10", "10.0.0.2", "192.168.1.50", "172.16.0.1", "172.31.255.255",
            "169.254.3.4", "100.64.0.1", "100.127.1.1", "mac-mini", "mac.local", "Mac.LOCAL", "nas.lan", "box.home.arpa",
            "app.localhost", "::1", "fe80::1", "fd12:3456::1", "fc00::2", "[::1]",
        ] {
            #expect(ExternalLLMServer.isLocalNetworkHost(host), "\(host) should be local")
        }
    }

    @Test func internetHostsAreNot() {
        for host in [
            "", "api.openai.com", "openrouter.ai", "generativelanguage.googleapis.com", "8.8.8.8", "172.32.0.1",
            "172.15.0.1", "100.63.0.1", "100.128.0.1", "192.169.1.1", "11.0.0.1", "2001:db8::1", "999.1.1.1", "1.2.3",
            "evil-local.com",
        ] {
            // "1.2.3" is a dotted name that isn't an address, so it is a domain.
            #expect(!ExternalLLMServer.isLocalNetworkHost(host), "\(host) should not be local")
        }
    }

    @Test func theServerAddressDecides() {
        #expect(ExternalLLM(url: "10.0.0.2:11434").isOnLocalNetwork)
        #expect(ExternalLLM(url: "http://localhost:1234/v1/models").isOnLocalNetwork)
        #expect(ExternalLLM(url: "https://api.openai.com/v1").isOnLocalNetwork == false)
        #expect(ExternalLLM(url: "https://generativelanguage.googleapis.com/v1beta/openai").isOnLocalNetwork == false)
        // No usable address: nothing is sent anywhere, but it isn't "local" either.
        #expect(ExternalLLM(url: "  ").isOnLocalNetwork == false)
    }
}

/// The key goes over plain http only where the engine would send it too (`is_local_network_host`).
@Suite struct KeyDestinationTests {
    @Test func fullWidthDotsDoNotMakeAnInternetHostLocal() {
        for host in ["example\u{3002}com", "example\u{FF0E}com", "api\u{FF61}openai\u{FF61}com"] {
            #expect(!ExternalLLMServer.mayReceiveKeyOverHTTP(host), "\(host) is not local")
        }
        #expect(ExternalLLMServer.mayReceiveKeyOverHTTP("mac\u{3002}local"))
    }

    @Test func theKeyFollowsTheEnginesHostList() {
        for host in [
            "localhost", "127.0.0.1", "127.1", "2130706433", "10.0.0.2", "192.168.1.50", "172.31.0.1", "100.64.0.1",
            "169.254.3.4", "mac-mini", "mac.local.", "app.localhost", "[::1]", "[fe80::1]", "[fd12:3456::1]",
            "[::ffff:192.168.1.1]",
        ] {
            #expect(!ExternalLLMServer.isInsecureKeyDestination("http://\(host):1234/v1"), "\(host) is local")
        }
        for host in [
            "nas.lan", "box.home.arpa", "api.openai.com", "8.8.8.8", "134744072", "[2001:db8::1]", "[::ffff:8.8.8.8]",
        ] {
            #expect(ExternalLLMServer.isInsecureKeyDestination("http://\(host):1234/v1"), "\(host) is not local")
            #expect(!ExternalLLMServer.isInsecureKeyDestination("https://\(host)/v1"))
        }
    }
}
