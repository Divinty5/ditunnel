// Linux GUI launcher. It never starts a terminal or shell, and its payload is a
// single bounded DEB rather than an archive containing caller-selected paths.
package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"sync"
)

const magic = "DTINST01"
const maxPayload = int64(1024 * 1024 * 1024)

var releaseVersion = regexp.MustCompile(`^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*)?$`)

type metadata struct {
	Version        string `json:"version"`
	Package        string `json:"package"`
	SHA256         string `json:"sha256"`
	Size           int64  `json:"size"`
	PackageVersion string `json:"packageVersion,omitempty"`
}

func (meta metadata) debianVersion() string {
	if meta.PackageVersion != "" {
		return meta.PackageVersion
	}
	if strings.Contains(meta.Version, "-") {
		return meta.Version + "-1"
	}
	return meta.Version
}

func (meta metadata) validPackageVersion() bool {
	if meta.PackageVersion == "" {
		return true
	} // historical installers
	base, suffix, found := strings.Cut(meta.Version, "-")
	tail := ""
	if found {
		tail = "+" + strings.ReplaceAll(suffix, "-", "+")
	}
	match := `^1:` + regexp.QuoteMeta(base) + `-[1-9][0-9]*` + regexp.QuoteMeta(tail) + `$`
	return regexp.MustCompile(match).MatchString(meta.PackageVersion)
}

func openPayload(file *os.File) (metadata, *io.SectionReader, error) {
	var meta metadata
	info, err := file.Stat()
	if err != nil {
		return meta, nil, err
	}
	end := info.Size()
	if end < 16 {
		return meta, nil, errors.New("missing installer trailer")
	}
	header := make([]byte, 4)
	if _, err = file.ReadAt(header, 0); err != nil || !bytes.Equal(header, []byte{0x7f, 'E', 'L', 'F'}) {
		return meta, nil, errors.New("invalid launcher")
	}
	tail := make([]byte, len(magic)+4)
	if _, err = file.ReadAt(tail, end-int64(len(tail))); err != nil {
		return meta, nil, err
	}
	if string(tail[4:]) != magic {
		return meta, nil, errors.New("invalid installer trailer")
	}
	length := int64(binary.LittleEndian.Uint32(tail[:4]))
	if length < 1 || length > 4096 || length > end-int64(len(tail))-4 {
		return meta, nil, errors.New("invalid metadata size")
	}
	start := end - int64(len(tail)) - length
	data := make([]byte, length)
	if _, err = file.ReadAt(data, start); err != nil {
		return meta, nil, err
	}
	if err = json.Unmarshal(data, &meta); err != nil {
		return meta, nil, err
	}
	if !releaseVersion.MatchString(meta.Version) || !meta.validPackageVersion() ||
		meta.Package != "Di-Tunnel-"+meta.Version+"-linux-amd64.deb" ||
		!regexp.MustCompile(`^[0-9a-f]{64}$`).MatchString(meta.SHA256) ||
		meta.Size < 1 || meta.Size > maxPayload || meta.Size > start-4 {
		return meta, nil, errors.New("invalid payload metadata")
	}
	return meta, io.NewSectionReader(file, start-meta.Size, meta.Size), nil
}

func copyVerified(reader io.Reader, dest io.Writer, meta metadata) error {
	hash := sha256.New()
	n, err := io.Copy(io.MultiWriter(dest, hash), io.LimitReader(reader, meta.Size+1))
	if err != nil {
		return err
	}
	if n != meta.Size || hex.EncodeToString(hash.Sum(nil)) != meta.SHA256 {
		return errors.New("payload checksum mismatch")
	}
	return nil
}

type messages struct{ question, progress, success, failure, integrity, unavailable string }

func language() messages {
	locale := os.Getenv("LC_ALL")
	if locale == "" {
		locale = os.Getenv("LC_MESSAGES")
	}
	if locale == "" {
		locale = os.Getenv("LANG")
	}
	if strings.HasPrefix(locale, "ru") {
		return messages{"Установить Di-Tunnel? Перед обновлением завершите запущенный Di-Tunnel через «Выйти». Система запросит пароль администратора.", "Устанавливаем Di-Tunnel…", "Di-Tunnel установлен. Откройте его из меню приложений.", "Не удалось установить Di-Tunnel.", "Не удалось проверить пакет Di-Tunnel.", "Нужна графическая сессия Ubuntu amd64 с Zenity и polkit. Также можно установить DEB через центр приложений."}
	}
	return messages{"Install Di-Tunnel? Before updating, exit the running Di-Tunnel app. The system will request administrator authentication.", "Installing Di-Tunnel…", "Di-Tunnel was installed. Open it from the app menu.", "Could not install Di-Tunnel.", "Could not verify the Di-Tunnel package.", "An Ubuntu amd64 graphical session with Zenity and polkit is required. You can also install the DEB with the software center."}
}

func dialog(kind, title, text string) error {
	cmd := exec.Command("/usr/bin/zenity", kind, "--no-markup", "--title="+title, "--text="+text)
	return cmd.Run() // nil streams go to /dev/null, never to a spawned terminal.
}

func packageCommand(path string) []string {
	return []string{"--disable-internal-agent", "/usr/bin/apt-get", "-o", "Dpkg::Use-Pty=0", "-o", "DPkg::Lock::Timeout=120",
		"-o", "APT::Get::allow-Downgrades=false", "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold",
		"install", "--reinstall", "--yes", "--no-remove", "--", path}
}

// Package manager output is bounded and shown only on failure in a GUI log dialog.
type boundedLog struct {
	dest      io.Writer
	remaining int64
	mutex     sync.Mutex
}

func (log *boundedLog) Write(data []byte) (int, error) {
	log.mutex.Lock()
	defer log.mutex.Unlock()
	n := len(data)
	if log.remaining > 0 {
		part := data
		if int64(len(part)) > log.remaining {
			part = part[:log.remaining]
		}
		written, err := log.dest.Write(part)
		log.remaining -= int64(written)
		if err != nil {
			return written, err
		}
	}
	return n, nil
}

func install(path, title, text, logPath string) error {
	log, err := os.OpenFile(logPath, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	defer log.Close()
	progress := exec.Command("/usr/bin/zenity", "--progress", "--pulsate", "--auto-close", "--no-cancel", "--title="+title, "--text="+text)
	input, err := progress.StdinPipe()
	if err != nil {
		return err
	}
	if err = progress.Start(); err != nil {
		input.Close()
		return err
	}
	_, _ = io.WriteString(input, "0\n")
	cmd := exec.Command("/usr/bin/pkexec", packageCommand(path)...)
	output := &boundedLog{dest: log, remaining: 1024 * 1024}
	cmd.Stdout, cmd.Stderr = output, output
	err = cmd.Run()
	_, _ = io.WriteString(input, "100\n")
	input.Close()
	_ = progress.Wait()
	return err
}

func run() int {
	verify := len(os.Args) == 2 && os.Args[1] == "--verify"
	if len(os.Args) != 1 && !verify {
		return 2
	}
	msg := language()
	title := "Di-Tunnel"
	fail := func(text string) int {
		if !verify && dialog("--error", title, text) != nil {
			_ = exec.Command("/usr/bin/notify-send", title, text).Run()
		}
		return 1
	}
	name, err := os.Executable()
	if err != nil {
		return fail(msg.integrity)
	}
	file, err := os.Open(name)
	if err != nil {
		return fail(msg.integrity)
	}
	defer file.Close()
	meta, payload, err := openPayload(file)
	if err != nil {
		return fail(msg.integrity)
	}
	title += " " + meta.Version
	if verify {
		if copyVerified(payload, io.Discard, meta) != nil {
			return 1
		}
		fmt.Println("VERIFIED", meta.Package)
		return 0
	}
	if runtime.GOOS != "linux" || runtime.GOARCH != "amd64" || os.Geteuid() == 0 ||
		os.Getenv("DISPLAY") == "" && os.Getenv("WAYLAND_DISPLAY") == "" {
		return fail(msg.unavailable)
	}
	for _, command := range []string{"/usr/bin/zenity", "/usr/bin/pkexec", "/usr/bin/apt-get", "/usr/bin/dpkg-query", "/usr/bin/dpkg-deb"} {
		if info, err := os.Stat(command); err != nil || info.Mode()&0111 == 0 {
			return fail(msg.unavailable)
		}
	}
	if err = dialog("--question", title, msg.question); err != nil {
		var exit *exec.ExitError
		if errors.As(err, &exit) && exit.ExitCode() == 1 {
			return 0
		}
		return fail(msg.unavailable)
	}
	temp, err := os.MkdirTemp("", "ditunnel-installer-")
	if err != nil {
		return fail(msg.failure)
	}
	defer os.RemoveAll(temp) // Only the directory just created by this process.
	path := filepath.Join(temp, meta.Package)
	dest, err := os.OpenFile(path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return fail(msg.failure)
	}
	err = copyVerified(payload, dest, meta)
	closeErr := dest.Close()
	if err != nil || closeErr != nil {
		return fail(msg.integrity)
	}
	packageVersion, err := exec.Command("/usr/bin/dpkg-deb", "--field", path, "Version").Output()
	if err != nil || !bytes.Equal(bytes.TrimSpace(packageVersion), []byte(meta.debianVersion())) {
		return fail(msg.integrity)
	}
	logPath := filepath.Join(temp, "install.log")
	if err = install(path, title, msg.progress, logPath); err != nil {
		var exit *exec.ExitError
		if errors.As(err, &exit) && exit.ExitCode() == 126 {
			return 0
		}
		_ = dialog("--error", title, msg.failure)
		_ = exec.Command("/usr/bin/zenity", "--text-info", "--title="+title, "--filename="+logPath, "--width=700", "--height=400").Run()
		return 1
	}
	installed, err := exec.Command("/usr/bin/dpkg-query", "-W", "-f=${db:Status-Status} ${Version}", "ditunnel:amd64").Output()
	if err != nil || !bytes.Equal(bytes.TrimSpace(installed), []byte("installed "+meta.debianVersion())) {
		return fail(msg.failure)
	}
	_ = dialog("--info", title, msg.success)
	return 0
}

func main() { os.Exit(run()) }
