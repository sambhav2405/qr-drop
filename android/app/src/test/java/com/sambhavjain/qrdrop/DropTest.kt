package com.sambhavjain.qrdrop

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class DropTest {
    @Test fun qrParseAndTrustedJson() {
        val fp = "a".repeat(64)
        val ok = Laptop.parse("qrdrop://c?h=192.168.1.5,8.8.8.8&p=47821&t=tok123&f=$fp&n=MyPC")!!
        assertEquals(listOf("192.168.1.5"), ok.hosts)
        assertEquals(47821, ok.port)
        assertEquals("tok123", ok.token)
        assertEquals("MyPC", ok.name)

        assertNull(Laptop.parse("qrdrop://c?h=8.8.8.8&p=47821&t=tok&f=$fp"))
        assertNull(Laptop.parse("qrdrop://c?h=192.168.1.5&p=47821&t=tok&f=short"))

        val t = TrustedLaptop(listOf("192.168.1.5"), 47821, fp, "MyPC", "key123", 999L)
        val parsed = TrustedLaptop.fromJson(JSONObject(t.toJson().toString()))
        assertEquals(t, parsed)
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
}
