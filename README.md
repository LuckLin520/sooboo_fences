# SooBoo Fences 官网（official_web）

静态单页官网，无构建依赖，任意静态服务器可直接托管。

## 目录结构

```
official_web/
├── index.html    # 官网单页（含 SEO meta / Open Graph / JSON-LD 结构化数据）
├── robots.txt    # 爬虫规则（含 AI 引擎 UA 白名单，GEO）
├── sitemap.xml   # 站点地图
├── llms.txt      # GEO：面向 AI 搜索引擎的产品事实摘要
└── assets/
    ├── icon.png        # 产品图标（复制自项目 Assets/）
    └── wechat-qr.png   # 客服微信二维码（复制自项目 Assets/）
```

## 上线前必做（TODO）

1. **替换域名**：`index.html` 中的 canonical / og:url / og:image、`robots.txt` 的 Sitemap、`sitemap.xml` 的 `<loc>`，目前均为占位 `https://fences.sooboo.top/`。
2. **放置安装包**：创建 `official_web/download/` 目录，放入 `SooBooFences-Setup-<版本>.exe`（`installer/build.ps1` 产物），文件名与 `index.html` 下载按钮 href 一致；版本更新后同步改 href。
3. **提交搜索引擎**：Google Search Console / Bing Webmaster / 百度站长平台提交 sitemap。
4. （可选）如启用 ICP 备案，在 footer 加备案号。

## 本地预览

```bash
cd official_web
python -m http.server 8090
# 浏览器打开 http://127.0.0.1:8090
```

## SEO / GEO 要点说明

- **SEO**：语义化单页结构（唯一 h1、section 分级标题）、meta description/keywords、canonical、Open Graph + Twitter Card 分享卡、`SoftwareApplication` / `WebSite` / `FAQPage` 三段 JSON-LD 结构化数据、robots.txt + sitemap.xml。
- **GEO（生成式引擎优化）**：`llms.txt` 提供事实性产品摘要；FAQ 区块问答式内容与 FAQPage 结构化数据对齐，便于 AI 引擎直接引用；robots.txt 明确放行 GPTBot / ClaudeBot / PerplexityBot 等抓取 UA；价格、版本、平台支持等关键事实以明文数字呈现。
