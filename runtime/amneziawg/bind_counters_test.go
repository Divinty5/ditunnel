package main

import (
	"github.com/amnezia-vpn/amneziawg-go/v3/conn"
	"net"
	"testing"
	"time"
)

func TestTransportCountersTrackActualDatagramsAndWriteFailures(t *testing.T) {
	server, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer server.Close()
	bind := &udpBind{source: "127.0.0.1"}
	receivers, _, err := bind.Open(0)
	if err != nil {
		t.Fatal(err)
	}
	defer bind.Close()
	deadline := time.Now().Add(3 * time.Second)
	server.SetDeadline(deadline)
	bind.socket.SetDeadline(deadline)
	ep, err := bind.ParseEndpoint(server.LocalAddr().String())
	if err != nil {
		t.Fatal(err)
	}
	if err := bind.Send([][]byte{{1}, {2, 3}}, ep); err != nil {
		t.Fatal(err)
	}
	buffer := make([]byte, 16)
	for i := 0; i < 2; i++ {
		_, peer, err := server.ReadFromUDP(buffer)
		if err != nil {
			t.Fatal(err)
		}
		if i == 1 {
			if _, err := server.WriteToUDP([]byte{4}, peer); err != nil {
				t.Fatal(err)
			}
		}
	}
	sizes := make([]int, 1)
	endpoints := make([]conn.Endpoint, 1)
	if n, err := receivers[0]([][]byte{buffer}, sizes, endpoints); err != nil || n != 1 {
		t.Fatalf("receive: %d %v", n, err)
	}
	if bind.sentPackets.Load() != 2 || bind.receivedPackets.Load() != 1 || bind.sendErrors.Load() != 0 {
		t.Fatal("wrong datagram counters")
	}
	bind.socket.Close() // Keep the reference to reproduce an OS write failure.
	if err := bind.Send([][]byte{{5}}, ep); err == nil {
		t.Fatal("write to closed socket succeeded")
	}
	if bind.sentPackets.Load() != 2 || bind.sendErrors.Load() != 1 {
		t.Fatal("failed write counted as sent")
	}
	fresh := &udpBind{}
	if fresh.sentPackets.Load() != 0 || fresh.receivedPackets.Load() != 0 || fresh.sendErrors.Load() != 0 {
		t.Fatal("counters leaked across attempts")
	}
}
