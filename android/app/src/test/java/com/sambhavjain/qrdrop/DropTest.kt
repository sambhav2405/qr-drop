package com.sambhavjain.qrdrop

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DropTest {
    @Test fun qrParseAndTrustedJson() {
        val fp = "a".repeat(64)
        val ok = Laptop.parse("qrdrop://c?h=192.168.1.5,127.0.0.1,8.8.8.8&p=47821&t=tok123&f=$fp&n=MyPC&r=rel999")!!
        assertEquals(listOf("192.168.1.5", "127.0.0.1"), ok.hosts)
        assertEquals(47821, ok.port)
        assertEquals("tok123", ok.token)
        assertEquals("MyPC", ok.name)
        assertEquals("rel999", ok.relay)

        assertNull(Laptop.parse("qrdrop://c?h=8.8.8.8&p=47821&t=tok&f=$fp"))
        assertNull(Laptop.parse("qrdrop://c?h=192.168.1.5&p=47821&t=tok&f=short"))

        val t = TrustedLaptop(listOf("192.168.1.5"), 47821, fp, "MyPC", "key123", 999L, "rel999")
        val parsed = TrustedLaptop.fromJson(JSONObject(t.toJson().toString()))
        assertEquals(t, parsed)

        val webQr = Laptop.parse("https://sambhav2405.github.io/qr-drop/#h=192.168.1.5,127.0.0.1&p=47821&t=tok123&f=$fp&r=rel999&n=MacBook")!!
        assertEquals(listOf("192.168.1.5", "127.0.0.1"), webQr.hosts)
        assertEquals(47821, webQr.port)
        assertEquals("tok123", webQr.token)
        assertEquals("MacBook", webQr.name)
        assertEquals("rel999", webQr.relay)
    }

    @Test fun hmacVector() {
        val key = "secret".toByteArray(Charsets.UTF_8)
        val hex = Net.hmacSha256Hex(key, "nonce|dev1|fp")
        assertEquals(64, hex.length)
        assertEquals(hex, Net.hmacSha256Hex(key, "nonce|dev1|fp"))
        assertNotEquals(hex, Net.hmacSha256Hex(key, "other|dev1|fp"))
    }

    @Test fun photoSyncFilter() {
        // Never bounce files from Download/QRDrop or hidden/thumb folders
        assertFalse(shouldSyncMedia("Download/QRDrop", "Screenshot_1.png", "both"))
        assertFalse(shouldSyncMedia("Pictures/Screenshots/.thumbnails", "thumb.jpg", "both"))
        assertFalse(shouldSyncMedia("Pictures/Screenshots", ".pending-123.png", "both"))

        assertTrue(shouldSyncMedia("Pictures/Screenshots", "Screenshot_2026.png", "both"))
        assertTrue(shouldSyncMedia("Pictures/Screenshots", "Screenshot_2026.png", "screenshots"))
        assertFalse(shouldSyncMedia("Pictures/Screenshots", "Screenshot_2026.png", "camera"))

        assertTrue(shouldSyncMedia("DCIM/Camera", "IMG_001.jpg", "both"))
        assertFalse(shouldSyncMedia("DCIM/Camera", "IMG_001.jpg", "screenshots"))
        assertTrue(shouldSyncMedia("DCIM/Camera", "IMG_001.jpg", "camera"))
    }

    @Test fun relayEncryptDecryptRoundTrip() {
        val fp = "b".repeat(64)
        val (up, down, key) = Relay.derive(fp, "secret-relay-key")
        assertTrue(up.startsWith("qd1_"))
        assertTrue(down.startsWith("qd1_"))
        assertNotEquals(up, down)
        assertEquals(32, key.size)

        val payload = "hello encrypted relay".toByteArray(Charsets.UTF_8)
        val frame = Relay.encryptFrame(key, "text", "clip.txt", payload, 60L)
        val decoded = Relay.decryptFrame(key, frame)!!
        assertEquals("text", decoded.kind)
        assertEquals("clip.txt", decoded.name)
        assertEquals(60L, decoded.ttl)
        assertTrue(decoded.msgId.isNotEmpty())
        assertArrayEquals(payload, decoded.payload)

        // Tampering with ciphertext must fail GCM authentication
        val bad = frame.copyOf()
        bad[bad.size - 1] = (bad[bad.size - 1].toInt() xor 1).toByte()
        assertNull(Relay.decryptFrame(key, bad))
    }

    @Test fun folderRelAndAgentTargets() {
        assertEquals("Trip Goa", MediaCompress.sanitizeFolderName("  Trip: Goa/2026  ").replace("2026", "2026").take(8))
        val items = listOf(Out("IMG_1.jpg", size = 5000L), Out("IMG_2.jpg", size = 6000L))
        val foldered = MediaCompress.applyFolderRel(items, "Trip/Photos")
        assertEquals("Trip Photos/IMG_1.jpg", foldered[0].rel)
        assertEquals("Trip Photos/IMG_2.jpg", foldered[1].rel)

        // 30s video targeted under 18.5 MB yields valid bounded bitrate
        val br = MediaCompress.targetVideoBitrate(30_000L, MediaCompress.AGENT_MAX_BYTES)
        assertTrue(br in 320_000..4_500_000)
    }
}
