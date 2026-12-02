package main

import "testing"

// Email links name the server's port unless it is 443 (-acme-http servers).
func TestAPIURL(t *testing.T) {
	for addr, want := range map[string]string{
		":443":         "https://api.example.com",
		":8443":        "https://api.example.com:8443",
		"0.0.0.0:8443": "https://api.example.com:8443",
		"bad":          "https://api.example.com",
	} {
		if got := apiURL("api.example.com", addr); got != want {
			t.Errorf("apiURL(%q) = %q, want %q", addr, got, want)
		}
	}
}
