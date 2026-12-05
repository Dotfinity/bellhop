# PostgreSQL with libfaketime, so a test can move the database server's clock while the node's stays the machine's.
# The harness preloads the library and points it at a file in the container that holds the offset.
ARG POSTGRES_IMAGE=postgres:18-alpine
FROM ${POSTGRES_IMAGE}
RUN apk add --no-cache libfaketime
