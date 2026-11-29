# The microVMs' root image, built by the engine itself (deploy/vm/build-images.sh, with the legacy builder: DOCKER_BUILDKIT=0, and
# `podman build` alike). Its context is a folder of four files: this one, build-root.sh, guest.tar (`docker save` of the guest
# image, deploy/vm/guest-root.Dockerfile) and root.json (the guest image's id, labels and environment). The image holds
# /out/root.img and /out/root.json, read-only to everyone; build-images.sh copies them out with a `docker run` as the sandbox's
# number.
#
# The guest image is read from its `docker save` archive, not by COPY --from: the legacy builder's COPY --from=<image> / adds the
# container's own init layer (/.dockerenv, /dev/console, /etc/mtab) and empties /etc/hosts, /etc/hostname and /etc/resolv.conf.
#
# debian:trixie-slim, 2026-11-18 (the runtime image's base). umoci and skopeo are pinned by their Debian version only: the
# digest-pinned base fixes the archive they come from in effect, and a point release that withdraws either version makes this
# build fail loudly rather than take another.
FROM docker.io/library/debian@sha256:a72b4433de1cf7d6bae0c4cee74d0547f58601a643b3375f070c51600d63b6b2
RUN apt-get update \
 && apt-get install -y --no-install-recommends e2fsprogs umoci=0.4.7+ds-4+b10 skopeo=1.18.0+ds1-1+b5 \
 && rm -rf /var/lib/apt/lists/*
COPY build-root.sh guest.tar root.json /in/
RUN mkdir /out \
 && bash /in/build-root.sh --from-archive /in/guest.tar /out/root.img \
 && cp /in/root.json /out/root.json \
 && chmod 0755 /out && chmod 0444 /out/root.img /out/root.json
