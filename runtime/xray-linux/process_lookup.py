"""Apply the bounded Linux process lookup fix to the pinned, verified Xray source."""
import hashlib
import re
import shutil
from pathlib import Path

INODE = r'''func findInodeInFiles(filePaths []string, targetHexAddr, portFallback string) (string, error) {
    separator := strings.LastIndexByte(targetHexAddr, ':')
    if separator < 0 { return "", errors.New("invalid process socket address") }
    port := targetHexAddr[separator:]
    exact, wildcard := "", ""
    exactAmbiguous, wildcardAmbiguous := false, false
    for _, path := range filePaths {
        file, err := os.Open(path)
        if os.IsNotExist(err) { continue }; if err != nil { return "", err }
        scanner := bufio.NewScanner(file)
        for scanner.Scan() {
            fields := strings.Fields(scanner.Text())
            if len(fields) < 10 || fields[9] == "0" { continue }
            local, inode := fields[1], fields[9]
            // IPv4 packets may belong to a dual-stack IPv6 socket.
            if local == targetHexAddr || separator == 8 && local == "0000000000000000FFFF0000" + targetHexAddr {
                if exact != "" && exact != inode { exactAmbiguous = true }; exact = inode
            } else if portFallback != "" && (local == "00000000"+port || local == strings.Repeat("0",32)+port) {
                if wildcard != "" && wildcard != inode { wildcardAmbiguous = true }; wildcard = inode
            }
        }
        err = scanner.Err(); file.Close(); if err != nil { return "", err }
    }
    if exactAmbiguous { return "", errors.New("ambiguous process socket") }
    if exact != "" { return exact, nil }
    if wildcardAmbiguous { return "", errors.New("ambiguous wildcard process socket") }
    return wildcard, nil
}
'''

FLATPAK = r'''func getAbsPath(pid string) (string, error) {
    processDir := "/proc/" + pid
    executable, err := os.Readlink(processDir + "/exe")
    if err != nil { return "", err }
    return resolveFlatpakExecutable(executable, processDir), nil
}

func resolveFlatpakExecutable(executable, processDir string) string {
    if !strings.HasPrefix(executable, "/app/") || filepath.Clean(executable) != executable { return executable }
    file, err := os.OpenFile(processDir + "/root/.flatpak-info", os.O_RDONLY|syscall.O_NONBLOCK, 0)
    if err != nil { return executable }
    defer file.Close()
    info, err := file.Stat()
    if err != nil || !info.Mode().IsRegular() || info.Size() > 65536 { return executable }
    scanner := bufio.NewScanner(io.LimitReader(file, 65537))
    instance, appPath := false, ""
    for scanner.Scan() {
        line := strings.TrimSpace(scanner.Text())
        if strings.HasPrefix(line, "[") { instance = line == "[Instance]"; continue }
        if instance && strings.HasPrefix(line, "app-path=") { appPath = strings.TrimPrefix(line, "app-path=") }
    }
    if scanner.Err() != nil || !filepath.IsAbs(appPath) { return executable }
    processFile, err := os.Stat(processDir + "/exe")
    if err != nil { return executable }
    candidate := filepath.Join(appPath, strings.TrimPrefix(executable, "/app/"))
    // ProtectHome hides user Flatpak installations from the service namespace.
    // O_PATH follows the host's mount namespace without opening file contents.
    const openPath = 0x200000 // Linux O_PATH, asm-generic/fcntl.h
    for _, path := range []string{candidate, "/proc/1/root" + candidate} {
        host, err := os.OpenFile(path, openPath|syscall.O_CLOEXEC, 0)
        if err != nil { continue }
        hostFile, statErr := host.Stat()
        canonical, pathErr := os.Readlink(fmt.Sprintf("/proc/self/fd/%d", host.Fd()))
        host.Close()
    // Metadata alone is insufficient: the mapped host file must be the very
    // same inode as the running process, not a shared Flatpak launcher.
        if statErr == nil && pathErr == nil && filepath.IsAbs(canonical) && os.SameFile(hostFile, processFile) { return canonical }
    }
    return executable
}
'''

def apply(source, specification):
    source = Path(source)
    path = source / 'common/net/find_process_linux.go'
    if hashlib.sha256(path.read_bytes()).hexdigest() != specification['processSourceSha256']:
        raise RuntimeError('Pinned Xray process source changed; review required')
    text = path.read_text()
    text = text.replace('"os"', '"os"\n"io"\n"path/filepath"\n"syscall"')
    for name, body in [('findInodeInFiles', INODE), ('getAbsPath', FLATPAK)]:
        text, count = re.subn(r'func '+name+r'\([^\n]*\n.*?\n}\n', lambda _: body, text, flags=re.S)
        if count != 1: raise RuntimeError('Unexpected pinned Xray function layout')
    path.chmod(0o644)
    path.write_text(text, newline='\n')
    shutil.copyfile(Path(__file__).with_name('process_lookup_test.go'), source/'common/net/ditunnel_process_linux_test.go')
    router = source / 'app/router/condition.go'
    if hashlib.sha256(router.read_bytes()).hexdigest() != specification['routerSourceSha256']:
        raise RuntimeError('Pinned Xray router source changed; review required')
    # Upstream now passes source and target as separate fields; no destination
    # string reconstruction is needed for IPv6 anymore.
    if 'net.FindProcess(network, srcIP, uint16(srcPort), dstIP, uint16(dstPort))' not in router.read_text():
        raise RuntimeError('Unexpected Xray process matcher layout')
    shutil.copyfile(Path(__file__).with_name('process_routing_test.go'), source/'app/router/ditunnel_process_linux_test.go')
