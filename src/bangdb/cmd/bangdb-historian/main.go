// Command bangdb-historian embeds knoxxr/bangdb for FactoryBuilder's L3
// Historian, SPC & FDC Analytics engine.
//
// It binds a local BangDB instance (single-file + WAL or :memory:) over a
// deterministic stdin/stdout NDJSON IPC pipe so the parent .NET runtime owns
// its exact lifecycle (closing stdin or sending {"op":"close"} checkpoints and
// releases file locks synchronously). When -http / -listen are supplied, it
// simultaneously exposes BangDB's built-in Web Console, /v1 BangDB Manager API,
// and binary TCP protocol on loopback.
package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/base64"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"math"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"

	"github.com/knoxxr/bangdb"
	"github.com/knoxxr/bangdb/httpapi"
	"github.com/knoxxr/bangdb/server"
)

type ipcRequest struct {
	Op   string          `json:"op"`
	SQL  string          `json:"sql"`
	Args json.RawMessage `json:"args"`
	Path string          `json:"path"`
}

func main() {
	var (
		dbPath   = flag.String("db", ":memory:", "BangDB file path or :memory:")
		httpAddr = flag.String("http", "", "Optional loopback HTTP/WebConsole/v1 address (e.g. 127.0.0.1:18080)")
		tcpAddr  = flag.String("listen", "", "Optional loopback BangDB wire server address (e.g. 127.0.0.1:7432)")
	)
	flag.Parse()

	db, err := bangdb.OpenWithOptions(*dbPath, &bangdb.Options{
		BusyTimeout: 5 * time.Second,
		CacheSize:   32 << 20,
	})
	if err != nil {
		writeReply(os.Stdout, map[string]any{
			"ok":    false,
			"error": err.Error(),
		})
		os.Exit(1)
	}

	var (
		boundHTTP string
		boundTCP  string
		httpSrv   *http.Server
		wireSrv   *server.Server
	)

	if strings.TrimSpace(*httpAddr) != "" {
		ln, lerr := listenWithFallback(*httpAddr)
		if lerr == nil {
			boundHTTP = "http://" + ln.Addr().String()
			httpSrv = &http.Server{
				Handler: httpapi.New(db, httpapi.Options{
					AllowOrigins:  []string{"*"},
					MaxConcurrent: 32,
				}),
				ReadHeaderTimeout: 10 * time.Second,
				ReadTimeout:       60 * time.Second,
				IdleTimeout:       2 * time.Minute,
			}
			go func() {
				_ = httpSrv.Serve(ln)
			}()
		}
	}

	if strings.TrimSpace(*tcpAddr) != "" {
		ln, lerr := listenWithFallback(*tcpAddr)
		if lerr == nil {
			boundTCP = ln.Addr().String()
			wireSrv = server.New(db, server.Options{
				MaxConns:    64,
				IdleTimeout: 10 * time.Minute,
			})
			go func() {
				_ = wireSrv.Serve(ln)
			}()
		}
	}

	shutdownAll := func() error {
		if httpSrv != nil {
			ctx, cancel := context.WithTimeout(context.Background(), 500*time.Millisecond)
			_ = httpSrv.Shutdown(ctx)
			cancel()
			httpSrv = nil
		}
		if wireSrv != nil {
			_ = wireSrv.Close()
			wireSrv = nil
		}
		return db.Close()
	}

	// Initial handshake line consumed by .NET BangDbHistorianDb constructor.
	writeReply(os.Stdout, map[string]any{
		"ok":      true,
		"version": bangdb.VersionString(),
		"path":    *dbPath,
		"httpUrl": boundHTTP,
		"tcpAddr": boundTCP,
	})

	reader := bufio.NewReaderSize(os.Stdin, 64<<10)
	for {
		line, rerr := reader.ReadBytes('\n')
		if len(bytes.TrimSpace(line)) > 0 {
			var req ipcRequest
			dec := json.NewDecoder(bytes.NewReader(line))
			dec.UseNumber()
			if derr := dec.Decode(&req); derr != nil {
				writeReply(os.Stdout, map[string]any{"ok": false, "error": "invalid request: " + derr.Error()})
			} else if req.Op == "close" {
				cerr := shutdownAll()
				if cerr != nil {
					writeReply(os.Stdout, map[string]any{"ok": false, "error": cerr.Error()})
					os.Exit(1)
				}
				writeReply(os.Stdout, map[string]any{"ok": true})
				return
			} else {
				handleRequest(os.Stdout, db, &req)
			}
		}
		if rerr != nil {
			if rerr != io.EOF {
				fmt.Fprintln(os.Stderr, "stdin error:", rerr)
			}
			_ = shutdownAll()
			return
		}
	}
}

func listenWithFallback(preferred string) (net.Listener, error) {
	ln, err := net.Listen("tcp", preferred)
	if err == nil {
		return ln, nil
	}
	host, _, splitErr := net.SplitHostPort(preferred)
	if splitErr != nil || host == "" {
		host = "127.0.0.1"
	}
	return net.Listen("tcp", net.JoinHostPort(host, "0"))
}

func handleRequest(out io.Writer, db *bangdb.DB, req *ipcRequest) {
	switch req.Op {
	case "exec":
		args, err := decodeArgs(req.Args)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		res, err := db.Exec(req.SQL, args...)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		writeReply(out, map[string]any{
			"ok":           true,
			"rowsAffected": res.RowsAffected,
			"lastInsertId": res.LastInsertID,
		})

	case "query":
		args, err := decodeArgs(req.Args)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		rows, err := db.Query(req.SQL, args...)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		cols := rows.Columns()
		outRows := make([][]any, 0, 32)
		for rows.Next() {
			outRows = append(outRows, encodeRow(rows.Values()))
		}
		qerr := rows.Err()
		_ = rows.Close()
		if qerr != nil {
			writeReply(out, map[string]any{"ok": false, "error": qerr.Error()})
			return
		}
		writeReply(out, map[string]any{
			"ok":      true,
			"columns": cols,
			"rows":    outRows,
		})

	case "export_csv":
		args, err := decodeArgs(req.Args)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		var buf bytes.Buffer
		n, err := db.ExportCSV(context.Background(), &buf, nil, req.SQL, args...)
		if err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		writeReply(out, map[string]any{
			"ok":   true,
			"rows": n,
			"csv":  buf.String(),
		})

	case "stats":
		problems, ierr := db.IntegrityCheck()
		integrityMsg := "ok"
		if ierr != nil {
			integrityMsg = ierr.Error()
		} else if len(problems) > 0 {
			integrityMsg = strings.Join(problems, "; ")
		}
		writeReply(out, map[string]any{
			"ok":        true,
			"version":   bangdb.VersionString(),
			"seq":       db.Seq(),
			"tables":    db.Tables(),
			"stats":     db.Stats(),
			"integrity": integrityMsg,
		})

	case "backup":
		if strings.TrimSpace(req.Path) == "" {
			writeReply(out, map[string]any{"ok": false, "error": "backup path is required"})
			return
		}
		if err := db.Backup(req.Path); err != nil {
			writeReply(out, map[string]any{"ok": false, "error": err.Error()})
			return
		}
		writeReply(out, map[string]any{"ok": true})

	default:
		writeReply(out, map[string]any{"ok": false, "error": "unknown op: " + req.Op})
	}
}

func decodeArgs(raw json.RawMessage) ([]any, error) {
	trimmed := strings.TrimSpace(string(raw))
	if trimmed == "" || trimmed == "null" {
		return nil, nil
	}
	dec := json.NewDecoder(strings.NewReader(trimmed))
	dec.UseNumber()
	var list []any
	if err := dec.Decode(&list); err != nil {
		return nil, err
	}
	out := make([]any, len(list))
	for i, item := range list {
		val, err := convertJSONValue(item)
		if err != nil {
			return nil, err
		}
		out[i] = val
	}
	return out, nil
}

func convertJSONValue(v any) (any, error) {
	switch x := v.(type) {
	case nil:
		return nil, nil
	case bool:
		if x {
			return int64(1), nil
		}
		return int64(0), nil
	case string:
		return x, nil
	case json.Number:
		s := x.String()
		if !strings.ContainsAny(s, ".eE") {
			if n, err := strconv.ParseInt(s, 10, 64); err == nil {
				return n, nil
			}
		}
		return strconv.ParseFloat(s, 64)
	default:
		return fmt.Sprint(x), nil
	}
}

func encodeRow(row []any) []any {
	out := make([]any, len(row))
	for i, v := range row {
		switch x := v.(type) {
		case nil:
			out[i] = nil
		case []byte:
			out[i] = base64.StdEncoding.EncodeToString(x)
		case bangdb.Decimal:
			out[i] = x.Float64()
		case float64:
			if math.IsNaN(x) || math.IsInf(x, 0) {
				out[i] = 0.0
			} else {
				out[i] = x
			}
		default:
			out[i] = x
		}
	}
	return out
}

func writeReply(w io.Writer, payload map[string]any) {
	var buf bytes.Buffer
	enc := json.NewEncoder(&buf)
	enc.SetEscapeHTML(false)
	_ = enc.Encode(payload)
	_, _ = w.Write(buf.Bytes())
}
