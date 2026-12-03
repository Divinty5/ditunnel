package main

import (
	"context"
	"errors"
	"io"
	"net"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// Loopback-only fault injection: drop every datagram from the first source port,
// forwarding all later flows to a real AWG peer. No system routes are modified.
func firstPortBlackhole(t *testing.T, server *net.UDPAddr) (*net.UDPConn, *atomic.Int64) {
	t.Helper()
	front, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	back, err := net.DialUDP("udp4", nil, server)
	if err != nil {
		front.Close()
		t.Fatal(err)
	}
	var workers sync.WaitGroup
	workers.Add(2)
	var active atomic.Value
	dropped := &atomic.Int64{}
	go func() {
		defer workers.Done()
		buffer := make([]byte, 65535)
		var blocked netip.AddrPort
		for {
			n, source, err := front.ReadFromUDPAddrPort(buffer)
			if err != nil {
				return
			}
			if !blocked.IsValid() {
				blocked = source
			}
			if source == blocked {
				dropped.Add(1)
				continue
			}
			active.Store(source)
			if _, err := back.Write(buffer[:n]); err != nil {
				return
			}
		}
	}()
	go func() {
		defer workers.Done()
		buffer := make([]byte, 65535)
		for {
			n, err := back.Read(buffer)
			if err != nil {
				return
			}
			if source, ok := active.Load().(netip.AddrPort); ok {
				if _, err := front.WriteToUDPAddrPort(buffer[:n], source); err != nil {
					return
				}
			}
		}
	}()
	t.Cleanup(func() { front.Close(); back.Close(); workers.Wait() })
	return front, dropped
}

func TestProtectedSocketRenewalRecoversAFlowWithNoHandshakeResponse(t *testing.T) {
	private1, public1 := testKeys(t, 41)
	private2, public2 := testKeys(t, 42)
	obfuscation := "jc=2\njmin=10\njmax=20\ns1=16\ns2=32\ns3=16\ns4=16\nh1=12345\nh2=23456\nh3=34567\nh4=45678\nheader_protection_key=" + strings.Repeat("03", 32) + "\nrandom_trailers=true\ndisable_cookies=true\n"
	server, serverNet, err := createDevice(testConfig("private_key="+private2+"\n"+obfuscation+"public_key="+public1+"\nallowed_ip=192.0.2.1/32\n", "192.0.2.2"), false)
	if err != nil {
		t.Fatal(err)
	}
	defer server.Close()
	if err := server.Up(); err != nil {
		t.Fatal(err)
	}
	state, err := server.IpcGet()
	if err != nil {
		t.Fatal(err)
	}
	var port string
	for _, line := range strings.Split(state, "\n") {
		if v, ok := strings.CutPrefix(line, "listen_port="); ok {
			port = v
		}
	}
	serverAddress, err := net.ResolveUDPAddr("udp4", "127.0.0.1:"+port)
	if err != nil {
		t.Fatal(err)
	}
	gate, dropped := firstPortBlackhole(t, serverAddress)
	bind := &udpBind{openSocket: func() (*net.UDPConn, error) { return net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)}) }}
	client, clientNet, err := createDeviceWithBind(testConfig("private_key="+private1+"\n"+obfuscation+"public_key="+public2+"\nendpoint="+gate.LocalAddr().String()+"\nallowed_ip=192.0.2.2/32\n", "192.0.2.1"), bind)
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	if err := client.Up(); err != nil {
		t.Fatal(err)
	}
	echo, err := serverNet.ListenUDPAddrPort(netip.MustParseAddrPort("192.0.2.2:9002"))
	if err != nil {
		t.Fatal(err)
	}
	defer echo.Close()
	go func() {
		buffer := make([]byte, 128)
		for {
			n, source, err := echo.ReadFrom(buffer)
			if err != nil {
				return
			}
			echo.WriteTo(buffer[:n], source)
		}
	}()
	connection, err := clientNet.Dial("udp", "192.0.2.2:9")
	if err != nil {
		t.Fatal(err)
	}
	defer connection.Close()
	connection.SetDeadline(time.Now().Add(16 * time.Second))
	payload := []byte("synthetic encrypted recovery")
	if _, err := connection.Write(payload); err != nil {
		t.Fatal(err)
	}
	// Give the protocol an actual retry on the blocked port, not merely one lost packet.
	deadline := time.Now().Add(7 * time.Second)
	for bind.sentPackets.Load() < 6 && time.Now().Before(deadline) {
		time.Sleep(10 * time.Millisecond)
	}
	if bind.sentPackets.Load() < 6 || bind.receivedPackets.Load() != 0 || dropped.Load() < 6 {
		t.Fatal("fault injection did not reproduce complete silence across retransmission")
	}
	before := bind.socket.LocalAddr().(*net.UDPAddr).Port
	candidate, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	if err := renewTransport(client, bind, func() (*net.UDPConn, error) { return candidate, nil }); err != nil {
		candidate.Close()
		t.Fatal(err)
	}
	if bind.socket.LocalAddr().(*net.UDPAddr).Port == before {
		t.Fatal("source port did not change")
	}
	// Production starts HTTPS after handshake; its initial UDP datagram only
	// triggers the handshake. Verify subsequent traffic on the recovered tunnel.
	deadline = time.Now().Add(7 * time.Second)
	for time.Now().Before(deadline) {
		state, err = client.IpcGet()
		if err == nil && strings.Contains(state, "last_handshake_time_sec=") && !strings.Contains(state, "last_handshake_time_sec=0\n") {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	tcp, err := serverNet.ListenTCPAddrPort(netip.MustParseAddrPort("192.0.2.2:9001"))
	if err != nil {
		t.Fatal(err)
	}
	defer tcp.Close()
	go func() {
		c, err := tcp.Accept()
		if err == nil {
			defer c.Close()
			io.Copy(c, c)
		}
	}()
	socks, err := newSOCKSServer(clientNet, testUser, testPassword)
	if err != nil {
		t.Fatal(err)
	}
	defer socks.close()
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go socks.serve(ctx)
	control := authClient(t, socks.port())
	request(t, control, 1, netip.MustParseAddrPort("192.0.2.2:9001"))
	if _, err = control.Write(payload); err != nil {
		t.Fatal(err)
	}
	buffer := make([]byte, len(payload))
	if _, err = io.ReadFull(control, buffer); err != nil || string(buffer) != string(payload) {
		t.Fatalf("encrypted TCP after renewal: %v", err)
	}
	control.Close()
	udpControl := authClient(t, socks.port())
	relay := request(t, udpControl, 3, netip.MustParseAddrPort("0.0.0.0:0"))
	udp, err := net.DialUDP("udp4", nil, net.UDPAddrFromAddrPort(relay))
	if err != nil {
		t.Fatal(err)
	}
	defer udp.Close()
	udp.SetDeadline(time.Now().Add(4 * time.Second))
	frame := append([]byte{0, 0, 0}, encodeAddress(netip.MustParseAddrPort("192.0.2.2:9002"))...)
	if _, err = udp.Write(append(frame, payload...)); err != nil {
		t.Fatal(err)
	}
	buffer = make([]byte, 256)
	n, err := udp.Read(buffer)
	if err != nil {
		t.Fatalf("encrypted UDP after renewal: %v", err)
	}
	_, reply, err := parseUDP(buffer[:n])
	if err != nil || string(reply) != string(payload) {
		t.Fatal("wrong encrypted UDP payload after renewal")
	}
	if bind.socketRenewals.Load() != 1 || bind.receivedPackets.Load() == 0 || bind.sendErrors.Load() != 0 {
		t.Fatal("wrong aggregate recovery counters")
	}
	state, err = client.IpcGet()
	if err != nil || strings.Contains(state, "last_handshake_time_sec=0\n") || !strings.Contains(state, "last_handshake_time_sec=") {
		t.Fatal("authenticated handshake not confirmed")
	}
}

func TestRenewalNeverCreatesAnUnprovisionedFallback(t *testing.T) {
	bind := &udpBind{}
	if err := renewTransport(nil, bind, func() (*net.UDPConn, error) { return nil, errors.New("unavailable") }); err == nil {
		t.Fatal("unprovisioned bind accepted")
	}
	if bind.socket != nil || bind.socketRenewals.Load() != 0 {
		t.Fatal("opened an unprovisioned fallback")
	}
}

func TestFailedRenewalRestoresOnlyTheProvisionedOpener(t *testing.T) {
	var opens int
	bind := &udpBind{openSocket: func() (*net.UDPConn, error) {
		opens++
		return net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	}}
	private, _ := testKeys(t, 43)
	dev, _, err := createDeviceWithBind(testConfig("private_key="+private+"\n", "192.0.2.1"), bind)
	if err != nil {
		t.Fatal(err)
	}
	defer dev.Close()
	if err = dev.Up(); err != nil {
		t.Fatal(err)
	}
	before := opens
	var failedOpens int
	err = renewTransport(dev, bind, func() (*net.UDPConn, error) { failedOpens++; return nil, errors.New("synthetic provision failure") })
	if err == nil || failedOpens != 1 || opens != before+1 || bind.socket == nil || bind.socketRenewals.Load() != 0 {
		t.Fatal("failed renewal did not restore the provisioned transport")
	}
}
