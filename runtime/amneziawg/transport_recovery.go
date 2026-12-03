package main

import (
	"errors"
	"net"

	"github.com/amnezia-vpn/amneziawg-go/v3/device"
)

// Reopen only through an explicitly provisioned transport. Android supplies an
// already protected socket; no generic OS-socket fallback is permitted here.
// BindUpdate preserves the peer, protocol timers and netstack.
func renewTransport(dev *device.Device, bind *udpBind, open func() (*net.UDPConn, error)) error {
	bind.mu.Lock()
	previous := bind.openSocket
	if previous == nil || open == nil {
		bind.mu.Unlock()
		return errors.New("provisioned transport required")
	}
	bind.openSocket = open
	bind.mu.Unlock()
	if err := dev.BindUpdate(); err != nil {
		bind.mu.Lock()
		bind.openSocket = previous
		bind.mu.Unlock()
		if dev.BindUpdate() != nil {
			return errors.New("protected transport restore failed")
		}
		return errors.New("protected transport renewal failed")
	}
	bind.socketRenewals.Add(1)
	return nil
}
