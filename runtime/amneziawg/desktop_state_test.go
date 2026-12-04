//go:build !android

package main

import (
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestDesktopStateNeverPublishesRawUAPI(t *testing.T) {
	for _, raw := range []string{"last_handshake_time_sec=0\nprivate_key=secret", "last_handshake_time_sec=bad", "last_handshake_time_sec=-1"} {
		if hasHandshake(raw) {
			t.Fatal("invalid handshake accepted")
		}
	}
	if !hasHandshake("private_key=secret\nlast_handshake_time_sec=123\n") {
		t.Fatal("authenticated handshake missing")
	}
	path := filepath.Join(t.TempDir(), "state")
	if err := writeDesktopState(path, desktopState{Version: 1, PID: 42, Confirmed: true, Sent: 6, Received: 1}); err != nil {
		t.Fatal(err)
	}
	data, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	if strings.Contains(string(data), "private") || len(data) > 512 {
		t.Fatal("unsafe snapshot")
	}
	var state desktopState
	if json.Unmarshal(data, &state) != nil || state.PID != 42 || !state.Confirmed {
		t.Fatal("invalid snapshot")
	}
}

func TestDesktopHandshakeUsesTunnelAddressFamily(t *testing.T) {
	if handshakeTarget(configuration{Addresses: []string{"2001:db8::1"}}) != "[2606:4700:4700::1111]:443" {
		t.Fatal("IPv6 control missing")
	}
	if handshakeTarget(configuration{Addresses: []string{"192.0.2.1", "2001:db8::1"}}) != "1.1.1.1:443" {
		t.Fatal("IPv4 control missing")
	}
}

func TestDesktopRenewalDoesNotReuseRequestedOldPort(t *testing.T) {
	bind := configurationBind(configuration{SourceAddress: "127.0.0.1"}, false)
	provisionDesktopTransport(bind)
	_, old, err := bind.Open(0)
	if err != nil {
		t.Fatal(err)
	}
	if err = bind.Close(); err != nil {
		t.Fatal(err)
	}
	occupied, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: int(old)})
	if err != nil {
		t.Fatal(err)
	}
	defer occupied.Close()
	_, fresh, err := bind.Open(old)
	if err != nil {
		t.Fatal(err)
	}
	defer bind.Close()
	if fresh == old {
		t.Fatal("renewal retained the previous source port")
	}
}
