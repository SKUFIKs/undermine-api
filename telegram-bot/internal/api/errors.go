package api

import "fmt"

// APIError is a non-2xx response from UnderMineApi. It implements error and can be
// extracted with errors.As, including when callers wrap it with request context.
type APIError struct {
	StatusCode int
	Code       string
	Message    string
	RequestID  string
}

func (e *APIError) Error() string {
	if e == nil {
		return "api error"
	}

	return fmt.Sprintf("under mine api: status=%d code=%s message=%s", e.StatusCode, e.Code, e.Message)
}

// HasCode reports whether the API error carries the given machine-readable code.
func (e *APIError) HasCode(code string) bool {
	return e != nil && e.Code == code
}
