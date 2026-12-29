// Loopback-only OpenSSH fixture. No shell, filesystem service or general forwarding.
package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/pem"
	"fmt"
	"io"
	"net"
	"os"
	"sync/atomic"

	"golang.org/x/crypto/ssh"
)

func must[T any](v T, err error) T {
	if err != nil {
		panic(err)
	}
	return v
}

func key() ed25519.PrivateKey {
	_, k, err := ed25519.GenerateKey(rand.Reader)
	return must(k, err)
}

func main() {
	socket := os.Args[1]
	listener := must(net.Listen("tcp4", "127.0.0.1:0"))
	port := listener.Addr().(*net.TCPAddr).Port
	client := key()
	pub := must(ssh.NewPublicKey(client.Public()))
	block := must(ssh.MarshalPrivateKey(client, "fixture"))
	if err := os.WriteFile("client", pem.EncodeToMemory(block), 0600); err != nil {
		panic(err)
	}
	var known bytes.Buffer
	var configs [2]ssh.ServerConfig
	for i := range configs {
		host := must(ssh.NewSignerFromKey(key()))
		configs[i].AddHostKey(host)
		configs[i].PublicKeyCallback = func(c ssh.ConnMetadata, k ssh.PublicKey) (*ssh.Permissions, error) {
			if c.User() != "fixture" || !bytes.Equal(pub.Marshal(), k.Marshal()) {
				return nil, fmt.Errorf("denied")
			}
			return nil, nil
		}
		fmt.Fprintf(&known, "[127.0.0.1]:%d %s", port, ssh.MarshalAuthorizedKey(host.PublicKey()))
	}
	if err := os.WriteFile("known", known.Bytes(), 0600); err != nil {
		panic(err)
	}
	fmt.Println(port)
	var active atomic.Int32
	go func() {
		for {
			c, err := listener.Accept()
			if err != nil {
				return
			}
			go serve(c, &configs[active.Load()], socket)
		}
	}()
	if _, err := os.Stdin.Read(make([]byte, 1)); err != nil {
		return
	}
	active.Store(1)
	fmt.Println("rotated")
	os.Stdin.Read(make([]byte, 1))
}

func serve(c net.Conn, cfg *ssh.ServerConfig, socket string) {
	defer c.Close()
	_, channels, requests, err := ssh.NewServerConn(c, cfg)
	if err != nil {
		return
	}
	go ssh.DiscardRequests(requests)
	for channel := range channels {
		switch channel.ChannelType() {
		case "session":
		case "direct-streamlocal@openssh.com":
			var forward struct {
				Path, Reserved string
				Port           uint32
			}
			if ssh.Unmarshal(channel.ExtraData(), &forward) != nil || forward.Path != socket {
				return
			}
		default:
			return
		}
		go relay(channel, socket)
	}
}

func relay(channel ssh.NewChannel, socket string) {
	stream, reqs, err := channel.Accept()
	if err != nil {
		return
	}
	defer stream.Close()
	if channel.ChannelType() == "session" {
		req := <-reqs
		var exec struct{ Command string }
		if req == nil || req.Type != "exec" || ssh.Unmarshal(req.Payload, &exec) != nil ||
			exec.Command != "docker system dial-stdio" {
			return
		}
		req.Reply(true, nil)
	}
	go ssh.DiscardRequests(reqs)
	engine, err := net.Dial("unix", socket)
	if err != nil {
		return
	}
	defer engine.Close()
	go func() { io.Copy(engine, stream); engine.Close() }()
	io.Copy(stream, engine)
}
