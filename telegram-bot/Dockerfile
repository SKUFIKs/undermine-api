FROM golang:1.23-alpine AS build

WORKDIR /src

COPY go.mod go.sum ./
RUN go mod download

COPY . .

RUN CGO_ENABLED=0 GOOS=linux go build \
    -trimpath \
    -ldflags="-s -w" \
    -o /out/undermine-tg-bot \
    ./cmd/bot

FROM alpine:3.21

RUN apk add --no-cache ca-certificates wget \
    && addgroup -S appuser \
    && adduser -S -G appuser -u 10001 appuser

COPY --from=build --chown=appuser:appuser /out/undermine-tg-bot /usr/local/bin/undermine-tg-bot

USER appuser

EXPOSE 9090

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD wget -q -O /dev/null http://127.0.0.1:9090/healthz || exit 1

ENTRYPOINT ["/usr/local/bin/undermine-tg-bot"]
