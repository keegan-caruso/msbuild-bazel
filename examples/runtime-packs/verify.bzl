"""Reuse the exact execution-platform products the pack SDK consumed."""

def _sdk_product(ctx):
    return [DefaultInfo(files = ctx.attr.product[DefaultInfo].files)]

sdk_product = rule(
    implementation = _sdk_product,
    attrs = {"product": attr.label(cfg = "exec", mandatory = True)},
)
