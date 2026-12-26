# The container images this repository runs, in one place, so that Dependabot raises them. Never built.
# Read by eng/image.sh (workflows) and tests/Shared/Containers/ContainerImages.cs (integration tests).
# Minor and patch updates merge themselves, a major waits for a person (.github/workflows/dependabot-merge.yml).

# Tools of the workflows, pinned to a digest: they see the source and what is released.
FROM zricethezav/gitleaks:v8.30.1@sha256:c00b6bd0aeb3071cbcb79009cb16a60dd9e0a7c60e2be9ab65d25e6bc8abbb7f AS gitleaks

FROM rhysd/actionlint:1.7.12@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 AS actionlint

FROM ghcr.io/zizmorcore/zizmor:1.33.1@sha256:ecd3ffe6158de1322e05a044ed43749bee12b1dccb7e1a7859bc6ac4b2a1c516 AS zizmor

FROM ghcr.io/zaproxy/zaproxy:2.17.1@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c AS zap

FROM cyclonedx/cyclonedx-cli:0.29.1@sha256:f025573a1dcc12971d711badf32bff1e030192a051a3a4987204fc6b79f91b6c AS cyclonedx-cli

# What the tests run against. A short tag moves by itself up to its last number.
FROM postgres:17 AS postgres

FROM rabbitmq:4-management AS rabbitmq

FROM nats:2.14 AS nats

FROM ghcr.io/zitadel/zitadel:v4.20.3 AS zitadel

FROM ghcr.io/navikt/mock-oauth2-server:2.1.10 AS mock-oauth2-server

FROM opensearchproject/opensearch:3.10.1 AS opensearch

FROM typesense/typesense:30.2 AS typesense
