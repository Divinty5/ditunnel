//go:build !android

package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"time"

	"github.com/amnezia-vpn/amneziawg-go/v3/device"
)

func run(ctx context.Context, cfg configuration) error {
	bind := configurationBind(cfg, false)
	provisionDesktopTransport(bind)
	dev, network, err := createDeviceWithBind(cfg, bind)
	if err != nil {
		return err
	}
	defer dev.Close()
	if err := dev.Up(); err != nil {
		return errors.New("AmneziaWG socket unavailable")
	}
	server, err := newSOCKSServer(network, cfg.Username, cfg.Password)
	if err != nil {
		return errors.New("SOCKS listener unavailable")
	}
	defer server.close()
	if cfg.ReadyFile != "" {
		// Write atomically so the host never observes a partial port number.
		if err := os.WriteFile(cfg.ReadyFile+".tmp", []byte(strconv.Itoa(server.port())), 0600); err != nil {
			return errors.New("readiness unavailable")
		}
		if err := os.Rename(cfg.ReadyFile+".tmp", cfg.ReadyFile); err != nil {
			return errors.New("readiness unavailable")
		}
		defer os.Remove(cfg.ReadyFile)
	}
	started := time.Now()
	handshakeMS := int64(0)
	writeState := func() {
		raw, err := dev.IpcGet()
		confirmed := err == nil && hasHandshake(raw)
		if confirmed && handshakeMS == 0 {
			handshakeMS = max(1, time.Since(started).Milliseconds())
		}
		state := desktopState{1, os.Getpid(), confirmed, handshakeMS, bind.sentPackets.Load(), bind.receivedPackets.Load(), bind.sendErrors.Load(), bind.socketRenewals.Load()}
		if cfg.ReadyFile != "" {
			_ = writeDesktopState(cfg.ReadyFile+".status", state)
		}
	}
	writeState()
	if cfg.ReadyFile != "" {
		defer os.Remove(cfg.ReadyFile + ".status")
		defer os.Remove(cfg.ReadyFile + ".status.tmp")
	}
	// Trigger the authenticated exchange through the in-memory stack. The TCP
	// socket cannot escape via host routes. It is cancelled before dev.Close.
	trigger, cancelTrigger := context.WithTimeout(ctx, 19*time.Second)
	defer cancelTrigger()
	go func() {
		socket, err := network.DialContext(trigger, "tcp", handshakeTarget(cfg))
		if err == nil {
			socket.Close()
		}
	}()
	tick := time.NewTicker(200 * time.Millisecond)
	defer tick.Stop()
	nextRenewal := 6 * time.Second
	fmt.Printf("READY_%d\n", server.port())
	done := make(chan error, 1)
	go func() { done <- server.serve(ctx) }()
	for {
		select {
		case <-tick.C:
			if time.Since(started) >= nextRenewal && nextRenewal <= 12*time.Second && bind.receivedPackets.Load() == 0 && bind.sentPackets.Load() > 0 && bind.sendErrors.Load() == 0 {
				// BindUpdate reuses the same physical source, interface and SO_MARK.
				_ = renewTransport(dev, bind, bind.openSocket)
				nextRenewal += 6 * time.Second
			}
			writeState()
			if handshakeMS > 0 {
				tick.Reset(5 * time.Second)
				cancelTrigger()
			}
		case <-ctx.Done():
			return nil
		case <-dev.Wait():
			return errors.New("AmneziaWG stopped")
		case <-done:
			if ctx.Err() != nil {
				return nil
			}
			return errors.New("SOCKS listener stopped")
		}
	}
}

// The device remembers its last listen port. An explicit opener must ignore
// that requested port so BindUpdate really changes the UDP tuple. udpBind.Open
// still applies the physical interface and SO_MARK before any packet is sent.
func provisionDesktopTransport(bind *udpBind) {
	family, source := "udp4", net.IPv4zero
	if bind.ipv6 {
		family, source = "udp6", net.IPv6zero
	}
	if bind.source != "" {
		source = net.ParseIP(bind.source)
	}
	bind.openSocket = func() (*net.UDPConn, error) {
		return net.ListenUDP(family, &net.UDPAddr{IP: source, Port: 0})
	}
}

func handshakeTarget(cfg configuration) string {
	values, _ := addresses(cfg.Addresses)
	for _, address := range values {
		if address.Is4() {
			return "1.1.1.1:443"
		}
	}
	return "[2606:4700:4700::1111]:443"
}

// The only published fields are generated counters, never raw UAPI.
type desktopState struct {
	Version      int   `json:"version"`
	PID          int   `json:"pid"`
	Confirmed    bool  `json:"confirmed"`
	Milliseconds int64 `json:"milliseconds"`
	Sent         int64 `json:"sent"`
	Received     int64 `json:"received"`
	Errors       int64 `json:"errors"`
	Renewals     int64 `json:"renewals"`
}

func hasHandshake(raw string) bool {
	for _, line := range strings.Split(raw, "\n") {
		if value, ok := strings.CutPrefix(line, "last_handshake_time_sec="); ok && value != "0" {
			if n, err := strconv.ParseInt(value, 10, 64); err == nil && n > 0 {
				return true
			}
		}
	}
	return false
}
func writeDesktopState(path string, state desktopState) error {
	data, err := json.Marshal(state)
	if err != nil {
		return err
	}
	if err = os.WriteFile(path+".tmp", data, 0600); err != nil {
		return err
	}
	return os.Rename(path+".tmp", path)
}

func main() {
	configPath := flag.String("config", "", "protected configuration file")
	owner := flag.Int("owner", 0, "owning process")
	validate := flag.Bool("validate", false, "validate configuration without opening transport sockets")
	version := flag.Bool("version", false, "runtime version")
	flag.Parse()
	if *version {
		fmt.Println("DiTunnel AmneziaWG bridge 1 b5928efb6ca1")
		return
	}
	cfg, err := readConfiguration(*configPath)
	if err == nil && *validate {
		var dev *device.Device
		dev, _, err = createDevice(cfg, true)
		if dev != nil {
			dev.Close()
		}
		if err == nil {
			fmt.Println("VALID")
			return
		}
	} else if err == nil {
		ctx, cancel := signal.NotifyContext(context.Background(), terminationSignals...)
		defer cancel()
		if *owner <= 0 {
			err = errors.New("owner required")
		} else {
			watch, watchErr := watchOwner(*owner)
			if watchErr != nil {
				err = errors.New("owner unavailable")
			} else {
				defer watch.close()
				go func() {
					tick := time.NewTicker(250 * time.Millisecond)
					defer tick.Stop()
					for {
						select {
						case <-ctx.Done():
							return
						case <-tick.C:
							if watch.exited() {
								cancel()
								return
							}
						}
					}
				}()
				err = run(ctx, cfg)
			}
		}
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, "ERROR_AWG_RUNTIME")
		os.Exit(1)
	}
}
