<p align="center">
  <img src="assets/banner.jpg" alt="Suno Exporter — Docker, Web Studio & MCP Server" width="100%" />
</p>

# Suno Exporter Docker + MCP

[![GHCR](https://img.shields.io/badge/GHCR-ghcr.io%2Fgringo1er--rgb%2Fsuno--exporter--docker-7c3aed?logo=docker&logoColor=white)](https://github.com/gringo1er-rgb/suno-exporter-docker/pkgs/container/suno-exporter-docker)
[![Release](https://img.shields.io/github/v/release/gringo1er-rgb/suno-exporter-docker?color=ec4899)](https://github.com/gringo1er-rgb/suno-exporter-docker/releases)
[![Platforms](https://img.shields.io/badge/platforms-linux%2Famd64%20%7C%20linux%2Farm64-0284c7)](https://github.com/gringo1er-rgb/suno-exporter-docker/actions)
[![License: MIT](https://img.shields.io/badge/license-MIT-10b981)](https://github.com/gringo1er-rgb/suno-exporter-docker)

Version conteneurisée de **Suno Exporter** (.NET 10 · ASP.NET Core · `ffmpeg` intégré) dotée :
- d'une **interface Web Studio** (sombre & clair) d'administration et d'utilisation avec **connexion Suno intégrée** (E-mail/Mot de passe, Google, Apple, Discord, Microsoft + 2FA, ou cookie `__session` en secours) ;
- d'un **serveur MCP (Model Context Protocol — Streamable HTTP)** sur `/mcp` pour connecter **Hermès** (ou tout autre agent IA) afin d'exporter et convertir automatiquement vos titres Suno en **MP3 taggés ID3v2.3** (pochette + paroles synchronisées `USLT`/`SYLT`) dans un répertoire mappé.

## Image publique GHCR (mise à jour automatique)

```
ghcr.io/gringo1er-rgb/suno-exporter-docker:latest
```

Chaque push sur `main` déclenche automatiquement GitHub Actions (`.github/workflows/docker.yml`) et publie l'image multi-architecture (`linux/amd64`, `linux/arm64`) sur GitHub Container Registry. Sur votre serveur Docker (Dockhand, Portainer, Watchtower ou `docker compose pull && docker compose up -d`), toute modification se déploie automatiquement depuis cette adresse d'image.

## Déploiement rapide (Docker Compose)

```yaml
services:
  suno-exporter:
    image: ghcr.io/gringo1er-rgb/suno-exporter-docker:latest
    container_name: suno-exporter
    restart: unless-stopped
    ports:
      - "8688:8688"
    environment:
      - PORT=8688
      - SUNO_DATA_DIR=/data
      - SUNO_EXPORT_DIR=/exports
      - TZ=Europe/Paris
    volumes:
      - ./data:/data
      - /chemin/vers/votre/musique:/exports
```

Ouvrez ensuite `http://<ip-serveur>:8688` :
1. Onglet **Administration & MCP** : cliquez sur **🔐 Se connecter à Suno** pour ouvrir le navigateur sécurisé intégré directement dans la page (e-mail/mot de passe, Google, Apple, Discord, Microsoft, 2FA). La session permanente (`__client` sur `auth.suno.com`, valide ~365 jours) est capturée et renouvelée automatiquement en arrière-plan toutes les 20 minutes par Suno Exporter, et le profil Chromium est fermé proprement pour mémoriser votre compte (l'option avancée par cookie `__session` reste également disponible).
2. Onglet **Bibliothèque** : parcourez vos espaces, écoutez un aperçu, exportez en M4A ou directement en MP3.
3. Onglet **Fichiers** : filtrez, écoutez, lisez les paroles `.txt`/`.lrc`, convertissez ou téléchargez vos fichiers.

## Connexion MCP (Hermès)

Dans `~/.hermes/config.yaml` :

```yaml
mcp_servers:
  suno_exporter:
    url: http://192.168.1.220:8688/mcp
    headers:
      Authorization: Bearer <votre_jeton_mcp>
    timeout: 300
    connect_timeout: 30
```

Le jeton Bearer est généré automatiquement au premier démarrage (visible et copiable dans **Administration & MCP**) ou peut être fixé par la variable `SUNO_MCP_TOKEN`.

### Outils MCP exposés
- `suno_status` — statut session Suno, répertoire d'export, compteurs et tâche en cours
- `suno_list_workspaces` — liste les espaces de travail Suno
- `suno_list_clips` — liste / recherche des pistes (titre, artiste, tags, modèle)
- `suno_get_clip` — fiche complète d'une piste (prompt, paroles, pochette)
- `suno_export_to_mp3` — exporte + déchiffre Mango + récupère paroles/pochette + convertit en MP3 ID3v2.3 dans `/exports` (par `clip_ids` ou par `query`)
- `suno_export_m4a` — exporte en M4A + sidecar TXT
- `suno_convert_to_mp3` — convertit des fichiers `.m4a`/`.wav` existants en MP3
- `suno_list_files` — liste les fichiers du répertoire mappé
- `suno_get_job` — avancement et historique des tâches

## Licence

MIT pour le code de l'application.
