use eframe::egui::*;

// Smooth's default blue and its light-theme variant with 4.5:1 contrast on white.
const BLUE: Color32 = Color32::from_rgb(122, 162, 247);
const BLUE_LIGHT_THEME: Color32 = Color32::from_rgb(84, 112, 170);
pub const FOLDER: &str = "\u{e8b7}";
pub const SEARCH: &str = "\u{e721}";
pub const GRID: &str = "\u{e80a}";
pub const LIST: &str = "\u{ea37}";
pub const SORT: &str = "\u{e8cb}";
pub const ADD: &str = "\u{e710}";
pub const MORE: &str = "\u{e712}";
pub const PREFS: &str = "\u{e713}";
pub const CLOSED: &str = "\u{e711}";
pub const EYE: &str = "\u{e7b3}";

pub const GRIP: &str = "\u{e700}";
pub fn fonts(ctx: &Context) {
    let mut defs = FontDefinitions::default();
    let dir = std::path::PathBuf::from(
        std::env::var_os("WINDIR").unwrap_or_else(|| "C:\\Windows".into()),
    )
    .join("Fonts");
    let mut register = |name: &str, file: &str, family: FontFamily| {
        let mut fonts = defs.families[&FontFamily::Proportional].clone();
        if let Ok(bytes) = std::fs::read(dir.join(file)) {
            defs.font_data
                .insert(name.into(), FontData::from_owned(bytes).into());
            fonts.insert(0, name.into());
        }
        defs.families.insert(family, fonts);
    };
    register("ui", "segoeui.ttf", FontFamily::Proportional);
    register("semi", "seguisb.ttf", FontFamily::Name("semi".into()));
    register(
        "symbols",
        if dir.join("SegoeIcons.ttf").exists() {
            "SegoeIcons.ttf"
        } else {
            "segmdl2.ttf"
        },
        FontFamily::Name("symbols".into()),
    );
    ctx.set_fonts(defs);
    ctx.options_mut(|o| o.zoom_with_keyboard = false);
}
pub fn bold(sz: f32) -> FontId {
    FontId::new(sz, FontFamily::Name("semi".into()))
}
pub fn symbols(sz: f32) -> FontId {
    FontId::new(sz, FontFamily::Name("symbols".into()))
}
pub fn quiet(ui: &Ui) -> Color32 {
    ui.visuals().weak_text_color()
}
pub fn accent(ui: &Ui) -> Color32 {
    ui.visuals().hyperlink_color
}
pub fn on_accent(ui: &Ui) -> Color32 {
    if ui.visuals().dark_mode {
        Color32::from_rgb(16, 16, 20)
    } else {
        Color32::WHITE
    }
}
pub fn tint(ui: &Ui) -> Color32 {
    accent(ui).gamma_multiply(0.13)
}

// The window paints a single continuous backdrop. These translucent surfaces
// preserve its hue as cards, controls and active segments are composited.
pub fn layer(ui: &Ui) -> Color32 {
    Color32::from_white_alpha(if ui.visuals().dark_mode { 17 } else { 117 })
}
pub fn well(ui: &Ui) -> Color32 {
    if ui.visuals().dark_mode {
        Color32::from_white_alpha(17)
    } else {
        Color32::from_black_alpha(14)
    }
}
pub fn raised(ui: &Ui) -> Color32 {
    Color32::from_white_alpha(if ui.visuals().dark_mode { 43 } else { 224 })
}
pub fn ring(ui: &Ui, rect: Rect, radius: u8) {
    ui.painter().rect_stroke(
        rect,
        radius,
        Stroke::new(2., accent(ui)),
        StrokeKind::Inside,
    );
}
pub fn theme(ctx: &Context, dark: bool) {
    ctx.set_theme(if dark { Theme::Dark } else { Theme::Light });
    let col = |a: [u8; 3], b: [u8; 3]| {
        let [r, g, b] = if dark { a } else { b };
        Color32::from_rgb(r, g, b)
    };
    let mut v = if dark {
        Visuals::dark()
    } else {
        Visuals::light()
    };
    let neutral = |white, black| {
        if dark {
            Color32::from_white_alpha(white)
        } else {
            Color32::from_black_alpha(black)
        }
    };
    let blue = if dark { BLUE } else { BLUE_LIGHT_THEME };
    let text = col([246, 246, 248], [22, 22, 26]);
    v.panel_fill = Color32::TRANSPARENT;
    v.window_fill = col([40, 37, 51], [246, 246, 252]);
    v.window_stroke = Stroke::new(1., neutral(41, 20));
    v.faint_bg_color = neutral(17, 11);
    v.extreme_bg_color = neutral(17, 14);
    v.text_edit_bg_color = Some(v.extreme_bg_color);
    v.override_text_color = Some(text);
    v.weak_text_color = Some(neutral(168, 158));
    v.selection.bg_fill = blue.gamma_multiply(0.28);
    v.selection.stroke = Stroke::new(2., blue);
    v.hyperlink_color = blue;
    v.error_fg_color = col([248, 113, 113], [220, 38, 38]);
    v.window_corner_radius = CornerRadius::same(19);
    v.menu_corner_radius = CornerRadius::same(14);
    v.widgets.noninteractive.bg_stroke = Stroke::new(1., neutral(23, 20));
    v.widgets.noninteractive.bg_fill = neutral(17, 14);
    v.widgets.noninteractive.fg_stroke = Stroke::new(1.4, text);
    v.widgets.noninteractive.corner_radius = CornerRadius::same(12);
    for (widget, fill) in [
        (&mut v.widgets.inactive, neutral(31, 20)),
        (&mut v.widgets.hovered, neutral(46, 31)),
        (&mut v.widgets.active, neutral(59, 39)),
        (&mut v.widgets.open, neutral(43, 28)),
    ] {
        widget.bg_fill = fill;
        widget.weak_bg_fill = fill;
        widget.bg_stroke = Stroke::NONE;
        widget.fg_stroke = Stroke::new(1.4, text);
        widget.corner_radius = CornerRadius::same(12);
        widget.expansion = 0.;
    }
    ctx.set_visuals(v);
    ctx.global_style_mut(|s| {
        s.spacing.item_spacing = vec2(7., 6.);
        s.spacing.button_padding = vec2(10., 6.);
        s.spacing.menu_margin = Margin::same(7);
        s.spacing.interact_size.y = 26.;
        s.text_styles
            .insert(TextStyle::Body, FontId::proportional(13.5));
        s.text_styles.insert(TextStyle::Button, bold(13.));
        s.text_styles
            .insert(TextStyle::Small, FontId::proportional(12.));
        s.text_styles.insert(TextStyle::Heading, bold(20.));
        s.animation_time = 0.13;
    });
}
pub fn glyph(ui: &mut Ui, icon: &str, hint: &str) -> Response {
    ui.add_sized(
        [30., 30.],
        Button::new(RichText::new(icon).font(symbols(15.)).color(quiet(ui)))
            .frame_when_inactive(false),
    )
    .on_hover_text(hint)
}
pub fn primary(ui: &mut Ui, title: &str) -> Response {
    ui.add(
        Button::new(RichText::new(title).font(bold(13.)).color(on_accent(ui)))
            .fill(accent(ui))
            .min_size(vec2(0., 34.))
            .corner_radius(14),
    )
}
pub fn title(ui: &mut Ui, text: &str) {
    ui.label(RichText::new(text).font(bold(20.)));
}
pub fn caption(ui: &mut Ui, text: &str) {
    ui.label(RichText::new(text).font(bold(12.5)).color(quiet(ui)));
}
pub fn ellipsis(ui: &Ui, text: &str, font: FontId, width: f32) -> String {
    let mut chars: Vec<_> = text.chars().take(200).collect();
    let mut s = chars.iter().collect::<String>();
    let fits = |s: &str| {
        ui.painter()
            .layout_no_wrap(s.into(), font.clone(), Color32::WHITE)
            .size()
            .x
            <= width
    };
    if !fits(&s) {
        let (mut lo, mut hi) = (0, chars.len());
        while lo < hi {
            let k = (lo + hi).div_ceil(2);
            if fits(&(chars[..k].iter().collect::<String>() + "…")) {
                lo = k
            } else {
                hi = k - 1;
            }
        }
        chars.truncate(lo);
        chars.push('…');
        s = chars.iter().collect();
    }
    s
}
pub fn nav(ui: &mut Ui, name: &str, icon: &str, badge: &str, active: bool) -> Response {
    let (r, res) = ui.allocate_exact_size(vec2(ui.available_width(), 33.), Sense::click());
    let color = ui.visuals().text_color();
    let paint = ui.painter();
    if res.hovered() {
        paint.rect_filled(r, 12, well(ui));
    }
    if active || res.has_focus() {
        ring(ui, r, 12);
    }
    paint.text(
        pos2(r.left() + 19., r.center().y),
        Align2::CENTER_CENTER,
        icon,
        symbols(15.),
        if active { accent(ui) } else { quiet(ui) },
    );
    let font = if active {
        bold(13.)
    } else {
        FontId::proportional(13.)
    };
    let text = ellipsis(
        ui,
        name,
        font.clone(),
        r.width() - if badge.is_empty() { 44. } else { 70. },
    );
    paint.text(
        pos2(r.left() + 38., r.center().y),
        Align2::LEFT_CENTER,
        text,
        font,
        color,
    );
    paint.text(
        r.right_center() - vec2(11., 0.),
        Align2::RIGHT_CENTER,
        badge,
        FontId::proportional(12.),
        quiet(ui),
    );
    res.on_hover_cursor(CursorIcon::PointingHand)
}

/// Four corner colours emulate Smooth's tinted glass even when Windows
/// transparency effects are disabled.
pub fn backdrop(ui: &Ui) {
    let panel = ui.ctx().content_rect();
    let mut mesh = Mesh::default();
    let tone = ui
        .ctx()
        .data(|d| d.get_temp::<f32>(Id::unique("tint-strength")))
        .unwrap_or(1.);
    let palette = if ui.visuals().dark_mode {
        [[30, 34, 50], [59, 41, 54], [44, 30, 43], [24, 27, 40]]
    } else {
        [
            [233, 239, 251],
            [250, 236, 244],
            [242, 231, 243],
            [224, 232, 247],
        ]
    };
    for (position, [r, g, b]) in [
        panel.left_top(),
        panel.right_top(),
        panel.right_bottom(),
        panel.left_bottom(),
    ]
    .into_iter()
    .zip(palette)
    {
        let neutral = if ui.visuals().dark_mode { 30. } else { 242. };
        let shade = |v: i32| (neutral + (v as f32 - neutral) * tone) as u8;
        mesh.colored_vertex(position, Color32::from_rgb(shade(r), shade(g), shade(b)));
    }
    mesh.add_triangle(0, 1, 2);
    mesh.add_triangle(2, 3, 0);
    ui.painter().add(Shape::mesh(mesh));
}
