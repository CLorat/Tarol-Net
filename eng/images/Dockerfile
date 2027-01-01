# The container images this repository runs, in one place, so that Dependabot raises them. Never built.
# Read by eng/image.sh (workflows) and tests/Shared/Containers/ContainerImages.cs (integration tests).
# Minor and patch updates merge themselves, a major waits for a person (.github/workflows/dependabot-merge.yml).

# Tools of the workflows, pinned to a digest: they see the source and what is released.
FROM zricethezav/gitleaks:v8.30.1@sha256:c00b6bd0aeb3071cbcb79009cb16a60dd9e0a7c60e2be9ab65d25e6bc8abbb7f AS gitleaks

FROM rhysd/actionlint:1.7.12@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 AS actionlint

FROM ghcr.io/zizmorcore/zizmor:1.34.0@sha256:7f345fd799c6c70a228d2e32e36cd5cf679fd622bc4431bc9cd8a8c02cda27c3 AS zizmor

FROM ghcr.io/zaproxy/zaproxy:2.17.1@sha256:fe2488fefce791fb4cb8588a19b0a3b055f50c66fb6fb729e0f91e3a2c9d88d8 AS zap

FROM cyclonedx/cyclonedx-cli:0.33.1@sha256:252c2e26f468c25fea1e63ecde1bc3198ad6e9dbb57f5ed3236bddcb2281b3a7 AS cyclonedx-cli

# What the tests run against. A short tag moves by itself up to its last number.
FROM postgres:19 AS postgres

FROM rabbitmq:4-management AS rabbitmq

FROM nats:2.15 AS nats

FROM ghcr.io/zitadel/zitadel:v4.23.2 AS zitadel

FROM ghcr.io/navikt/mock-oauth2-server:8.1.1 AS mock-oauth2-server

FROM opensearchproject/opensearch:3.10.1 AS opensearch

FROM typesense/typesense:30.2 AS typesense
