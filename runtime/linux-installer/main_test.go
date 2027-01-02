package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"slices"
	"testing"
)

func fixture(t *testing.T, meta metadata, payload []byte) *os.File {
	t.Helper()
	data := append([]byte{0x7f, 'E', 'L', 'F', 0}, payload...)
	encoded, err := json.Marshal(meta)
	if err != nil {
		t.Fatal(err)
	}
	data = append(data, encoded...)
	data = binary.LittleEndian.AppendUint32(data, uint32(len(encoded)))
	data = append(data, magic...)
	path := filepath.Join(t.TempDir(), "installer.run")
	if err = os.WriteFile(path, data, 0600); err != nil {
		t.Fatal(err)
	}
	file, err := os.Open(path)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { file.Close() })
	return file
}

func TestPayloadIntegrityAndMetadataBounds(t *testing.T) {
	payload := []byte("synthetic DEB payload")
	hash := sha256.Sum256(payload)
	meta := metadata{"0.7.4", "Di-Tunnel-0.7.4-linux-amd64.deb", hex.EncodeToString(hash[:]), int64(len(payload)), ""}
	file := fixture(t, meta, payload)
	parsed, section, err := openPayload(file)
	if err != nil {
		t.Fatal(err)
	}
	var output bytes.Buffer
	if err = copyVerified(section, &output, parsed); err != nil || !bytes.Equal(output.Bytes(), payload) {
		t.Fatalf("payload failed: %v", err)
	}
	tampered := slices.Clone(payload)
	tampered[0] ^= 1
	bad := fixture(t, meta, tampered)
	parsed, section, err = openPayload(bad)
	if err != nil {
		t.Fatal(err)
	}
	if copyVerified(section, io.Discard, parsed) == nil {
		t.Fatal("tampering accepted")
	}
	for _, change := range []func(*metadata){
		func(m *metadata) { m.Package = "../../outside.deb" },
		func(m *metadata) { m.Size = maxPayload + 1 },
		func(m *metadata) { m.Size = -1 },
		func(m *metadata) { m.Version = "0.7.4;echo" },
		func(m *metadata) { m.SHA256 = "invalid" },
	} {
		invalid := meta
		change(&invalid)
		if _, _, err = openPayload(fixture(t, invalid, payload)); err == nil {
			t.Fatal("invalid metadata accepted")
		}
	}
}

func TestPrereleaseInstallerKeepsReleaseLabelAndUsesDebianRevision(t *testing.T) {
	payload := []byte("synthetic DEB payload")
	hash := sha256.Sum256(payload)
	meta := metadata{"0.7.6-wi-fi.2", "Di-Tunnel-0.7.6-wi-fi.2-linux-amd64.deb", hex.EncodeToString(hash[:]), int64(len(payload)), ""}
	parsed, section, err := openPayload(fixture(t, meta, payload))
	if err != nil {
		t.Fatal(err)
	}
	if parsed != meta || parsed.debianVersion() != "0.7.6-wi-fi.2-1" {
		t.Fatalf("unexpected release metadata: %+v", parsed)
	}
	if err = copyVerified(section, io.Discard, parsed); err != nil {
		t.Fatal(err)
	}
}

func TestChronologicalPackageVersionMustMatchVisibleLabel(t *testing.T) {
	payload := []byte("synthetic DEB payload")
	hash := sha256.Sum256(payload)
	meta := metadata{"0.7.7-audit.1", "Di-Tunnel-0.7.7-audit.1-linux-amd64.deb", hex.EncodeToString(hash[:]), int64(len(payload)), "1:0.7.7-70032+audit.1"}
	parsed, _, err := openPayload(fixture(t, meta, payload))
	if err != nil || parsed.debianVersion() != meta.PackageVersion {
		t.Fatal(parsed, err)
	}
	for _, wrong := range []string{"1:0.7.7-70032+filter.2", "1:0.7.7-0000+audit.1", "1:0.8.0-70032+audit.1", "0.7.7-audit.1-1"} {
		invalid := meta
		invalid.PackageVersion = wrong
		if _, _, err := openPayload(fixture(t, invalid, payload)); err == nil {
			t.Fatal(wrong)
		}
	}
}

func TestPackagePathIsOneArgumentAndInstallCannotRemovePackages(t *testing.T) {
	path := "/tmp/synthetic space/;not-a-shell-command.deb"
	args := packageCommand(path)
	if args[1] != "/usr/bin/apt-get" || args[len(args)-1] != path || args[len(args)-2] != "--" {
		t.Fatal(args)
	}
	if !slices.Contains(args, "--no-remove") || !slices.Contains(args, "APT::Get::allow-Downgrades=false") || slices.Contains(args, "-c") {
		t.Fatal(args)
	}
}

func TestPackageManagerLogIsBoundedWithoutFailingTheChild(t *testing.T) {
	var out bytes.Buffer
	log := boundedLog{dest: &out, remaining: 12}
	if n, err := log.Write(bytes.Repeat([]byte("x"), 10000)); err != nil || n != 10000 {
		t.Fatal(n, err)
	}
	if n, err := log.Write([]byte("tail")); err != nil || n != 4 {
		t.Fatal(n, err)
	}
	if out.Len() != 12 {
		t.Fatal(out.Len())
	}
}
