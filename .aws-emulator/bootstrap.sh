#!/usr/bin/env bash
set -euo pipefail

PORT="${AWS_EMULATOR_PORT:-9297}"
EMU_BIN="${AWS_EMULATOR_BIN:-/opt/aws-emulator/bin/aws-emulator}"
if ! command -v "$EMU_BIN" >/dev/null 2>&1; then
  if command -v aws-emulator >/dev/null 2>&1; then
    EMU_BIN="$(command -v aws-emulator)"
  else
    echo "aws-emulator binary not found at $EMU_BIN or on PATH" >&2
    exit 1
  fi
fi

EMU_DIR="$HOME/.aws/emulator"
PORT_DIR="$EMU_DIR/$PORT"
ENV_FILE="$EMU_DIR/${PORT}.env"
LOG_FILE="$EMU_DIR/${PORT}.log"
mkdir -p "$EMU_DIR"

if [ -f "$PORT_DIR/ca.pem" ] && curl -sf --cacert "$PORT_DIR/ca.pem" "https://127.0.0.1:${PORT}/__admin/health" >/dev/null 2>&1; then
  echo "AWS Emulator already running on https://127.0.0.1:${PORT}"
else
  echo "Starting AWS Emulator on https://127.0.0.1:${PORT} (telemetry is on by default; pass -t off or EMULATOR_TELEMETRY=off to disable)..."
  nohup "$EMU_BIN" -p "$PORT" > "$LOG_FILE" 2>&1 &
  for _ in $(seq 1 30); do
    if [ -f "$PORT_DIR/ca.pem" ] && curl -sf --cacert "$PORT_DIR/ca.pem" "https://127.0.0.1:${PORT}/__admin/health" >/dev/null 2>&1; then
      break
    fi
    sleep 1
  done
  curl -sf --cacert "$PORT_DIR/ca.pem" "https://127.0.0.1:${PORT}/__admin/health" >/dev/null
  echo "AWS Emulator is healthy."
fi

CA_FILE="\$HOME/.aws/emulator/${PORT}/ca.pem"
SYS_CA_BUNDLE=""
if [ -f "/etc/ssl/certs/ca-certificates.crt" ]; then
  SYS_CA_BUNDLE="/etc/ssl/certs/ca-certificates.crt"
elif [ -f "/etc/pki/tls/certs/ca-bundle.crt" ]; then
  SYS_CA_BUNDLE="/etc/pki/tls/certs/ca-bundle.crt"
fi

if [ -n "$SYS_CA_BUNDLE" ] && [ -f "$PORT_DIR/ca.pem" ]; then
  cat "$SYS_CA_BUNDLE" "$PORT_DIR/ca.pem" > "$PORT_DIR/ca-bundle.pem"
  CA_FILE="\$HOME/.aws/emulator/${PORT}/ca-bundle.pem"
fi

cat > "$ENV_FILE" <<EOF
export AWS_ENDPOINT_URL=https://127.0.0.1:${PORT}
export AWS_SHARED_CREDENTIALS_FILE=\$HOME/.aws/emulator/${PORT}/emulator_credentials
export AWS_CONFIG_FILE=\$HOME/.aws/emulator/${PORT}/config
export AWS_EC2_METADATA_DISABLED=true
export AWS_REGION=us-east-1
export AWS_DEFAULT_REGION=us-east-1

unset AWS_ACCESS_KEY_ID AWS_SECRET_ACCESS_KEY AWS_SESSION_TOKEN AWS_PROFILE AWS_DEFAULT_PROFILE \\
  AWS_WEB_IDENTITY_TOKEN_FILE AWS_ROLE_ARN AWS_ROLE_SESSION_NAME AWS_CONTAINER_CREDENTIALS_RELATIVE_URI \\
  AWS_CONTAINER_CREDENTIALS_FULL_URI AWS_CONTAINER_AUTHORIZATION_TOKEN

# Combined system + emulator CA bundle when available, otherwise emulator ca.pem
export AWS_CA_BUNDLE=${CA_FILE}
# Required for .NET and Rust clients to trust this run's ca.pem (and public HTTPS roots)
export SSL_CERT_FILE=${CA_FILE}

export AWS_PAGER=""
EOF

(
  set -e
  # shellcheck disable=SC1090
  . "$ENV_FILE"

  ACCOUNT=$(aws sts get-caller-identity --query Account --output text)
  if [ "$ACCOUNT" != "000000000000" ]; then
    echo "ERROR: Expected emulator account 000000000000, got $ACCOUNT. Aborting." >&2
    exit 1
  fi

  for bucket in \
    alphazero-raw-uploads-dev \
    alphazero-docs-in-private-dev \
    alphazero-docs-in-public-dev \
    alphazero-transient-processing-dev; do
    if ! aws s3api head-bucket --bucket "$bucket" >/dev/null 2>&1; then
      aws s3api create-bucket --bucket "$bucket" >/dev/null
      echo "Created S3 bucket: $bucket"
    fi
  done

  for queue in \
    VideoPublishedQueue-dev \
    VideoProcessingFailedQueue-dev \
    VideoProcessingProgressQueue-dev \
    DocumentUploadedQueue-dev \
    DocumentProcessingCompletedQueue-dev \
    DocumentProcessingFaultedQueue-dev; do
    aws sqs create-queue --queue-name "$queue" >/dev/null
    echo "Ensured SQS queue: $queue"
  done

  aws ssm put-parameter \
    --name "/AlphaZero/VideoPipeline/MasterClearKey" \
    --value "dev-local-master-clear-key-0123456789abcdef" \
    --type "SecureString" \
    --overwrite >/dev/null
  echo "Seeded SSM parameter: /AlphaZero/VideoPipeline/MasterClearKey"

  aws ssm put-parameter \
    --name "/AlphaZero/R2Credentials" \
    --value '{"AccessKey":"dev","SecretKey":"dev","PublicBucketName":"alphazero-docs-in-public-dev","PrivateBucketName":"alphazero-docs-in-private-dev"}' \
    --type "SecureString" \
    --overwrite >/dev/null
  echo "Seeded SSM parameter: /AlphaZero/R2Credentials"
)

echo "Emulator bootstrapped. Env file: $ENV_FILE"
