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
    && adduser -S -G appuser -u 10001 appuser \
    && mkdir -p /app/data/captcha \
    && chown -R appuser:appuser /app

WORKDIR /app

COPY --from=build --chown=appuser:appuser /out/undermine-tg-bot /usr/local/bin/undermine-tg-bot

USER appuser

EXPOSE 9091

ENV HEALTHCHECK_URL=http://127.0.0.1:9091/healthz

ENV CAPTCHA_DATASET_DIR=/app/data/captcha

HEALTHCHECK --interval=30s --timeout=5s --start-period=360s --retries=3 \
    CMD wget -q -O /dev/null "$HEALTHCHECK_URL" || exit 1

ENTRYPOINT ["/usr/local/bin/undermine-tg-bot"]
